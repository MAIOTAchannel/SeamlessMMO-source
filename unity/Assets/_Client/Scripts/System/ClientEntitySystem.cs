using LiteNetLib;
using LiteNetLib.Utils;
using NetworkPackets.Entity;
using NetworkPackets.Zone;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;

public class ClientEntitySystem : MonoBehaviour, INetworkPacketHandler
{
    private const float MaxSmoothTransferDistance = 2f;
    /// <summary>binding 適用後、この秒数以内に届く自エンティティ despawn と owner spawn をゾーン転送の窓口として扱う。</summary>
    private const float TransferSpawnWindowSeconds = 3f;
    private bool _awaitingTransferSpawn;
    private float _awaitingTransferSpawnDeadline = float.NegativeInfinity;
    private int _deferredLocalDespawnEntityId = -1;
    private float _deferredLocalDespawnDeadline = float.NegativeInfinity;

    /// <summary>
    /// 非同期 spawn 中に DespawnEntityPacket が到着した entityId を記録する。
    /// spawn 完了後にここに含まれていれば即座に破棄する。
    /// </summary>
    private readonly HashSet<int> _pendingDespawns = new();
    private readonly HashSet<int> _spawningEntities = new();
    private ClientZoneCoordinateFrame _coordinateFrame;
    private readonly Dictionary<int, AdminObjectStatePacket> _pendingAdminObjectStates = new();

    /// <summary>
    /// ネットワーク初期化順に依存しないよう、可能な時点でクライアントへパケットハンドラーを登録します。
    /// </summary>
    private void Awake()
    {
        RegisterWithNetworkManager();
    }

    /// <summary>
    /// Awake 時に Client が未生成だった場合へ備え、シーン開始後に登録を再試行します。
    /// </summary>
    private void Start()
    {
        RegisterWithNetworkManager();
    }

    /// <summary>
    /// 現在の Client を検索し、エンティティ関連パケットの受信先として自身を追加します。
    /// </summary>
    private void RegisterWithNetworkManager()
    {
        FindFirstObjectByType<Client>()?.AddPacketHandler(this);
    }

    /// <summary>
    /// スポーン、デスポーン、ゾーン移動完了の通知を、それぞれの状態更新処理へ割り当てます。
    /// </summary>
    /// <param name="processor">パケットを処理するプロセッサ。</param>
    public void RegisterPacketHandlers(NetPacketProcessor processor)
    {
        processor.SubscribeReusable<SpawnEntityPacket>(OnSpawnEntityReceived);
        processor.SubscribeReusable<DespawnEntityPacket>(OnDespawnEntityReceived);
        processor.SubscribeReusable<ZoneTransferredPacket>(OnZoneTransferred);
        processor.SubscribeReusable<AdminObjectStatePacket>(OnAdminObjectStateReceived);
    }

    /// <summary>
    /// 再利用される受信パケットから必要値を先にコピーし、Addressables の非同期生成へ安全に引き渡します。
    /// </summary>
    /// <param name="packet">処理対象のパケット。</param>
    public void OnSpawnEntityReceived(SpawnEntityPacket packet)
    {
        // SubscribeReusable は packet を使い回すため、await をまたぐ前に必要な値をコピーしておく
        int entityId = packet.EntityId;
        string entityType = packet.EntityType;
        Vector3 position = new Vector3(packet.X, packet.Y, packet.Z);

        Debug.Log($"Received SpawnEntityPacket: EntityId={entityId}, EntityType={entityType}, Position={position}, IsOwner={packet.IsOwner}");

        bool isOwner = packet.IsOwner;

        _ = SpawnPlayerAsync(entityId, entityType, position, isOwner, GetCoordinateFrame().Generation);
    }

    /// <summary>
    /// ゾーン移動時の既存所有者を優先して再利用し、それ以外は重複を防ぎながら Addressables から生成・登録します。
    /// </summary>
    /// <param name="entityId">対象を識別する ID。</param>
    /// <param name="entityType">エンティティType。</param>
    /// <param name="position">使用する位置。</param>
    /// <param name="isOwner">所有エンティティとして扱う場合は <c>true</c>。</param>
    /// <returns>非同期処理を表すタスク。</returns>
    private async Task SpawnPlayerAsync(int entityId, string entityType, Vector3 position, bool isOwner, int frameGeneration)
    {
        bool transferWindow = isOwner && _awaitingTransferSpawn && Time.unscaledTime <= _awaitingTransferSpawnDeadline;
        if (isOwner)
        {
            _awaitingTransferSpawn = false;
            _awaitingTransferSpawnDeadline = float.NegativeInfinity;
        }

        if (TryReuseLocalPlayerForZoneTransfer(entityId, position, isOwner))
        {
            // 保持していた自エンティティは新 ID へ引き継がれたので、保留 despawn は消化済み。
            _deferredLocalDespawnEntityId = -1;
            return;
        }

        if (transferWindow && _deferredLocalDespawnEntityId >= 0)
        {
            // reuse に失敗した場合のみ、保持していた自エンティティを新 spawn の前に破壊する。
            int deferredId = _deferredLocalDespawnEntityId;
            _deferredLocalDespawnEntityId = -1;
            ApplyDeferredLocalDespawn(deferredId);
        }

        if (NetworkEntityManager.GetEntity(entityId) != null)
        {
            Debug.LogWarning($"Ignored duplicate SpawnEntityPacket before instantiate: EntityId={entityId}");
            return;
        }

        _pendingDespawns.Remove(entityId);
        _spawningEntities.Add(entityId);

        GameObject obj = AdminBuiltinObjectFactory.IsRegistered(entityType)
            ? AdminBuiltinObjectFactory.Create(entityType, position, Quaternion.identity, Vector3.one)
            : await NetworkEntitySpawner.InstantiateAsync(entityType, position, isOwner: isOwner);

        _spawningEntities.Remove(entityId);

        if (obj == null)
        {
            _pendingDespawns.Remove(entityId);
            _pendingAdminObjectStates.Remove(entityId);
            return;
        }

        // Addressables await 中に zone frame が切り替わった object は旧 local 座標で生成される。
        // 登録前に release して、次の正しい frame packet にだけ任せる。
        if (frameGeneration != GetCoordinateFrame().Generation)
        {
            NetworkEntitySpawner.Release(obj);
            return;
        }

        if (_pendingDespawns.Remove(entityId))
        {
            _pendingAdminObjectStates.Remove(entityId);
            Debug.Log($"Despawn arrived during async spawn, releasing: EntityId={entityId}");
            NetworkEntitySpawner.Release(obj);
            return;
        }

        if (NetworkEntityManager.GetEntity(entityId) != null)
        {
            Debug.LogWarning($"Released duplicate spawned object: EntityId={entityId}");
            NetworkEntitySpawner.Release(obj);
            return;
        }

        NetworkEntityManager.RegisterEntity(entityId, obj);
        if (_pendingAdminObjectStates.Remove(entityId, out AdminObjectStatePacket state))
            ApplyAdminObjectState(obj, state);

        if (!isOwner)
            FrostWorldOverlayPresenter.RegisterEnemy(obj);

        // クライアントでは PlayerMovement の自走シミュレーションを止める。
        // owner は ClientMovementSystem の予測 (PlayerMovement.Move) で、
        // リモートはサーバー位置への補間で動かす。これを止めないと owner は
        // PlayerMovement.Update と予測で二重にシミュレート（=二重重力）され、
        // 通常時は補正で隠れているが、サーバー移動直後の補正抑制中に露呈してカクつく。
        if (obj.TryGetComponent(out PlayerMovement clientMovement))
        {
            clientMovement.SetSimulationPaused(true);
        }

        // エンティティ登録後に SetLocalEntity を呼ぶことで、登録前に MoveInputPacket が
        // 送信され MoveUpdatePacket が届いても GetEntity が null を返す競合を防ぐ。
        if (isOwner)
        {
            FindFirstObjectByType<Client>()?.SetLocalEntity(entityId);
            BindLocalCamera(obj.transform);
        }

        FindFirstObjectByType<ClientCombatSystem>()?.ApplyPendingHealth(entityId);
    }

    private void OnAdminObjectStateReceived(AdminObjectStatePacket packet)
    {
        if (packet == null)
            return;
        GameObject obj = NetworkEntityManager.GetEntity(packet.EntityId);
        if (obj == null)
        {
            _pendingAdminObjectStates[packet.EntityId] = new AdminObjectStatePacket
            {
                EntityId = packet.EntityId, ObjectId = packet.ObjectId, PrefabId = packet.PrefabId, X = packet.X, Y = packet.Y, Z = packet.Z,
                RotX = packet.RotX, RotY = packet.RotY, RotZ = packet.RotZ, RotW = packet.RotW, ScaleX = packet.ScaleX, ScaleY = packet.ScaleY,
                ScaleZ = packet.ScaleZ, WorldRevision = packet.WorldRevision,
            };
            return;
        }
        ApplyAdminObjectState(obj, packet);
    }

    private static void ApplyAdminObjectState(GameObject obj, AdminObjectStatePacket packet)
    {
        if (obj == null || packet == null)
            return;
        obj.transform.SetPositionAndRotation(new Vector3(packet.X, packet.Y, packet.Z), new Quaternion(packet.RotX, packet.RotY, packet.RotZ, packet.RotW));
        obj.transform.localScale = new Vector3(packet.ScaleX, packet.ScaleY, packet.ScaleZ);
    }

    /// <summary>
    /// 所有プレイヤーの GameObject を維持したまま新 ID と位置へ引き継ぎ、カメラと予測状態も同時に更新します。
    /// </summary>
    /// <param name="entityId">対象を識別する ID。</param>
    /// <param name="position">使用する位置。</param>
    /// <param name="isOwner">所有エンティティとして扱う場合は <c>true</c>。</param>
    /// <returns>処理に成功した場合は <c>true</c>、それ以外は <c>false</c>。</returns>
    private bool TryReuseLocalPlayerForZoneTransfer(int entityId, Vector3 position, bool isOwner)
    {
        if (!isOwner)
        {
            return false;
        }

        Client client = FindFirstObjectByType<Client>();
        if (client == null || !client.HasLocalEntity)
        {
            return false;
        }

        GameObject localPlayer = NetworkEntityManager.GetEntity(client.LocalEntityId);
        if (localPlayer == null)
        {
            return false;
        }

        int oldEntityId = client.LocalEntityId;
        if (oldEntityId != entityId &&
            (NetworkEntityManager.GetEntity(entityId) != null ||
             !NetworkEntityManager.TryReassignEntityId(oldEntityId, entityId)))
        {
            return false;
        }

        Vector3 currentPosition = localPlayer.transform.position;
        Vector3 reusePosition = Vector3.Distance(currentPosition, position) <= MaxSmoothTransferDistance
            ? currentPosition
            : position;

        if (localPlayer.TryGetComponent(out PlayerMovement movement))
        {
            Vector3 preservedVelocity = movement.Velocity;
            movement.Teleport(reusePosition);
            movement.SetVelocity(preservedVelocity);
        }
        else
        {
            localPlayer.transform.position = reusePosition;
        }

        client.SetLocalEntity(entityId);
        FindFirstObjectByType<ClientCombatSystem>()?.ApplyPendingHealth(entityId);
        FindFirstObjectByType<ClientMovementSystem>()?.ResetEntityState(oldEntityId, entityId, reusePosition);
        //BindLocalCamera(localPlayer.transform);
        Debug.Log($"Reused local player for zone transfer: newEntityId={entityId}");
        return true;
    }

    /// <summary>
    /// owner プレイヤーの transform に3人称カメラを追従させる。
    /// カメラがまだ無ければ Main Camera に動的に付与し、シーン手編集を不要にする。
    /// </summary>
    private void BindLocalCamera(Transform playerTransform)
    {
        ThirdPersonCamera camera = ThirdPersonCamera.Instance;
        if (camera == null)
        {
            Camera mainCamera = Camera.main;
            if (mainCamera == null)
            {
                Debug.LogWarning("ThirdPersonCamera をバインドできません: Main Camera が見つかりません。");
                return;
            }
            camera = mainCamera.gameObject.AddComponent<ThirdPersonCamera>();
        }

        camera.SetTarget(playerTransform);
    }

    /// <summary>
    /// Gateway が転送をコミットした後のゾーン ID を、クライアントの現在地として記録します。
    /// </summary>
    /// <param name="packet">処理対象のパケット。</param>
    private void OnZoneTransferred(ZoneTransferredPacket packet)
    {
        Client client = FindFirstObjectByType<Client>();
        // ZoneTransferred は Gateway 専用 control binding であり、Zone 由来 envelope 内から
        // 到着した同名 packet を binding 更新として解釈してはならない。
        if (client != null && client.IsDispatchingZoneFrame)
            return;
        ClientZoneCoordinateFrame frame = GetCoordinateFrame();
        int previousGeneration = frame.Generation;
        if (!frame.TryApplyBinding(packet))
        {
            Debug.LogWarning("[ClientEntitySystem] Rejected ZoneTransferred with an invalid coordinate frame.");
            return;
        }
        if (frame.Generation != previousGeneration)
            _pendingAdminObjectStates.Clear();
        int previousZoneId = client?.CurrentZoneId ?? -1;
        client?.SetCurrentZone(packet.ZoneId);
        FindFirstObjectByType<ClientCombatSystem>()?.ResetGuardianTelegraphs(packet.BootLifecycleId);
        client?.ApplyZoneBinding(packet);
        // 実際のゾーン変更の binding。新 spawn が届くまでの窓口を開き、自エンティティの despawn を
        // 遅らせ、旧 snapshot 位置への補正を止めて予測を継続させる（境界でのフリーズ・引き戻しを防ぐ）。
        if (client != null && client.HasLocalEntity && previousZoneId >= 0 && previousZoneId != packet.ZoneId)
        {
            _awaitingTransferSpawn = true;
            _awaitingTransferSpawnDeadline = Time.unscaledTime + TransferSpawnWindowSeconds;
            FindFirstObjectByType<ClientMovementSystem>()?.SuppressCorrectionForPendingTransfer(client.LocalEntityId);
        }
        Debug.Log($"[ClientEntitySystem] Zone transferred: zoneId={packet.ZoneId}");
    }

    private ClientZoneCoordinateFrame GetCoordinateFrame()
    {
        if (_coordinateFrame == null)
        {
            Client client = FindFirstObjectByType<Client>();
            _coordinateFrame = client != null
                ? client.GetComponent<ClientZoneCoordinateFrame>() ?? client.gameObject.AddComponent<ClientZoneCoordinateFrame>()
                : FindFirstObjectByType<ClientZoneCoordinateFrame>();
        }

        return _coordinateFrame;
    }

    private void Update()
    {
        // 転送窓口で保持した自エンティティの despawn が、期限までに owner spawn で消化されなかった
        // 場合はここで破壊する（ゾーン転送が失敗・中断した場合の後始末）。
        if (_deferredLocalDespawnEntityId >= 0 && Time.unscaledTime > _deferredLocalDespawnDeadline)
        {
            int entityId = _deferredLocalDespawnEntityId;
            _deferredLocalDespawnEntityId = -1;
            ApplyDeferredLocalDespawn(entityId);
        }
    }

    /// <summary>転送窓口で保持していた自エンティティを、通常の despawn 後始末として破壊します。</summary>
    private void ApplyDeferredLocalDespawn(int entityId)
    {
        Client client = FindFirstObjectByType<Client>();
        if (client != null && client.LocalEntityId == entityId)
        {
            ThirdPersonCamera.Instance?.ClearTarget();
            client.SetLocalEntity(-1);
        }
        FindFirstObjectByType<ClientMovementSystem>()?.RemoveEntityState(entityId);
        NetworkEntityManager.RemoveEntity(entityId);
    }

    /// <summary>
    /// 所有者が対象なら入力とカメラ追従を先に解除し、その後に登録済みインスタンスを解放します。
    /// </summary>
    /// <param name="packet">処理対象のパケット。</param>
    public void OnDespawnEntityReceived(DespawnEntityPacket packet)
    {
        // ゾーン転送の確定窓口で自エンティティの despawn が届いた場合、新 spawn 受領まで破壊を遅らせる。
        // ここで破壊すると Addressables 再生成（数秒）が走り、フリーズ→テレポートとして見える。
        // GameObject と LocalEntityId は保持するので、予測・カメラ・reuse 経路がそのまま生き続ける。
        if (_awaitingTransferSpawn && Time.unscaledTime <= _awaitingTransferSpawnDeadline)
        {
            Client transferClient = FindFirstObjectByType<Client>();
            if (transferClient != null && transferClient.LocalEntityId == packet.EntityId)
            {
                _deferredLocalDespawnEntityId = packet.EntityId;
                _deferredLocalDespawnDeadline = Time.unscaledTime + TransferSpawnWindowSeconds;
                return;
            }
        }

        _pendingAdminObjectStates.Remove(packet.EntityId);
        FindFirstObjectByType<ClientMovementSystem>()?.RemoveEntityState(packet.EntityId);
        FindFirstObjectByType<ClientCombatSystem>()?.DiscardPendingHealth(packet.EntityId);

        Client client = FindFirstObjectByType<Client>();
        if (client != null && client.LocalEntityId == packet.EntityId)
        {
            ThirdPersonCamera.Instance?.ClearTarget();
            client.SetLocalEntity(-1);
        }

        if (_spawningEntities.Contains(packet.EntityId))
        {
            _pendingDespawns.Add(packet.EntityId);
            return;
        }

        NetworkEntityManager.RemoveEntity(packet.EntityId);
    }
}
