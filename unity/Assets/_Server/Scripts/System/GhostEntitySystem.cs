using System.Collections.Generic;
using System.Threading.Tasks;
using LiteNetLib;
using LiteNetLib.Utils;
using NetworkPackets.Movement;
using UnityEngine;

/// <summary>
/// ゾーンを跨いだエンティティの相互表示を実現するシステム。
///
/// 送信側: 自ゾーンが権威を持つエンティティ（プレイヤー・NPC）の位置と速度を、一定周期で
/// EntityGhostUpdatePacket として Gateway へ送る。Gateway は送信元以外の全ゾーンへ中継する。
///
/// 受信側: 他ゾーンから届いた状態をもとに、シミュレーションしない表示専用の「ゴースト」を生成して
/// NetworkEntityManager と GatewayConnector の興味管理へ登録する。以後は既存の可視判定・配信経路に乗り、
/// クライアントには通常のエンティティと同じ SpawnEntityPacket / MoveUpdatePacket として届く。
/// エンティティ ID は権威ゾーンが発行した合成 ID（設計 §7）をそのまま使うため、全ゾーンで一意。
///
/// シーン編集を避けるため、NpcDirector と同様に Server が存在するシーンへ自己ブートストラップする。
/// </summary>
[DefaultExecutionOrder(-1)]
public class GhostEntitySystem : MonoBehaviour, INetworkPacketHandler
{
    [Tooltip("自ゾーンのエンティティ状態を他ゾーンへ配信する周期（秒）。")]
    [Min(0.02f)]
    [SerializeField] private float broadcastIntervalSec = 0.1f;
    [Tooltip("この秒数の間、更新が届かなかったゴーストを破棄する（権威ゾーンの停止・切断対策）。")]
    [Min(0.5f)]
    [SerializeField] private float ghostTimeoutSec = 3f;

    private Server _server;
    private GatewayConnector _connector;
    private float _nextBroadcastTime;
    private string _broadcastSourceManagerId = string.Empty;
    private long _broadcastSourceGeneration;
    private readonly GhostStreamState _streamState = new();
    private GhostOwnedStreamState _ownedStreamState;

    /// <summary>受信したゴーストの状態。生成完了前は Object が null のまま最新状態だけ更新される。</summary>
    private sealed class GhostRecord
    {
        public GameObject Object;
        public string EntityType;
        public string SessionId;
        public Vector3 Position;
        public Vector3 Velocity;
        public uint SnapshotSequence;
        public string SourceZoneManagerId;
        public long SourceZoneGeneration;
        public ulong StreamGeneration;
        public ulong StreamSequence;
        public float LastUpdateTime;
    }

    /// <summary>エンティティID → 受信中のゴースト。</summary>
    private readonly Dictionary<int, GhostRecord> _ghosts = new();

    /// <summary>セッションID → そのプレイヤーを表すゴーストのエンティティID。自己複製防止の即時破棄に使う。</summary>
    private readonly Dictionary<string, int> _ghostEntityIdBySession = new();

    /// <summary>前回の配信で他ゾーンへ知らせた自ゾーンエンティティの ID。消えた ID に破棄通知を送るために保持する。</summary>
    private HashSet<int> _lastBroadcastIds = new();
    private HashSet<int> _currentBroadcastIds = new();
    private readonly List<int> _entityIdScratch = new();
    private readonly List<int> _removalScratch = new();

    /// <summary>
    /// シーンロード後、Server が存在し GhostEntitySystem が未追加であれば Server の GameObject へ自己追加します。
    /// </summary>
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        Server server = FindFirstObjectByType<Server>();
        if (server == null || server.GetComponent<GhostEntitySystem>() != null)
            return;

        server.gameObject.AddComponent<GhostEntitySystem>();
    }

    /// <summary>
    /// 同一 GameObject 上のサーバー・Gateway 接続を取得し、ゴースト制御パケットを受信できるよう自身を登録します。
    /// </summary>
    private void Awake()
    {
        _server = GetComponent<Server>();
        _connector = GetComponent<GatewayConnector>();
        _ownedStreamState = new GhostOwnedStreamState((ulong)System.DateTime.UtcNow.Ticks);
        _server.AddPacketHandler(this);
    }

    /// <summary>
    /// Gateway から中継されるゴースト更新・破棄パケットを購読します。
    /// </summary>
    /// <param name="processor">パケットを処理するプロセッサ。</param>
    public void RegisterPacketHandlers(NetPacketProcessor processor)
    {
        processor.SubscribeReusable<EntityGhostUpdatePacket, NetPeer>(OnGhostUpdate);
        processor.SubscribeReusable<EntityGhostRemovePacket, NetPeer>(OnGhostRemove);
    }

    /// <summary>
    /// 一定周期で自ゾーンのエンティティ状態を配信し、更新が途絶えたゴーストを破棄します。
    /// NpcDirector / ServerMovementSystem の配信（LateUpdate）と同じタイミングで位置が確定した後に走ります。
    /// </summary>
    /// <summary>
    /// ゴースト配信で使い回すパケット。送信は Gateway ごとに同期へ書き切るので、
    /// 呼び出しから戻った時点で中身は保持されていない。
    /// </summary>
    private readonly EntityGhostUpdatePacket _reusableGhostUpdate = new();
    private readonly EntityGhostRemovePacket _reusableGhostRemove = new();

    private void LateUpdate()
    {
        SweepTimedOutGhosts();

        if (_connector == null || !_connector.HasGatewayConnection)
            return;

        float now = Time.unscaledTime;
        if (now < _nextBroadcastTime)
            return;

        _nextBroadcastTime = now + broadcastIntervalSec;

        using var phase = ZoneServerMetrics.MeasureFramePhase(ZoneFramePhase.Ghost);
        BroadcastOwnedEntities();
    }

    // -------------------------------------------------------------------------
    // 送信側（自ゾーン権威エンティティの状態配信）
    // -------------------------------------------------------------------------

    /// <summary>
    /// プレウォーム中を除くプレイヤーと登録済み NPC の状態を全 Gateway へ送り、
    /// 前回配信から消えたエンティティには破棄通知を送ります。
    /// </summary>
    private void BroadcastOwnedEntities()
    {
        if (!_connector.TryGetGhostSource(out _broadcastSourceManagerId, out _broadcastSourceGeneration))
            return;

        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        _currentBroadcastIds.Clear();

        _connector.CopyActivePlayerEntityIdsTo(_entityIdScratch);
        int playerCount = _entityIdScratch.Count;
        foreach (int entityId in _entityIdScratch)
        {
            string sessionId = _connector.TryGetSessionId(entityId, out string sid) ? sid : string.Empty;
            SendGhostUpdate(entityId, GatewayConnector.PlayerPrefabKey, sessionId);
        }

        _connector.CopyNpcEntityIdsTo(_entityIdScratch);
        int npcCount = _entityIdScratch.Count;
        foreach (int entityId in _entityIdScratch)
        {
            if (_connector.TryGetNpcEntityType(entityId, out string entityType))
                SendGhostUpdate(entityId, entityType, string.Empty);
        }

        foreach (int entityId in _lastBroadcastIds)
        {
            if (!_currentBroadcastIds.Contains(entityId))
            {
                // 送信は Gateway ごとに同期に書き切るので、1 個を詰め替えて使い回す。
                _reusableGhostRemove.SourceZoneId = _connector.ZoneIntId;
                _reusableGhostRemove.SourceZoneManagerId = _broadcastSourceManagerId;
                _reusableGhostRemove.SourceZoneGeneration = _broadcastSourceGeneration;
                AssignRemoveStreamVersion(entityId, _reusableGhostRemove);
                _reusableGhostRemove.EntityId = entityId;
                _connector.SendControlToGateways(_reusableGhostRemove);
            }
        }

        (_lastBroadcastIds, _currentBroadcastIds) = (_currentBroadcastIds, _lastBroadcastIds);
        ZoneServerMetrics.RecordGhostBroadcast(System.Diagnostics.Stopwatch.GetTimestamp() - start, playerCount, npcCount);
    }

    /// <summary>
    /// 1体のエンティティの現在位置・速度からゴースト更新パケットを組み立てて全 Gateway へ送ります。
    /// </summary>
    /// <param name="entityId">対象を識別する ID。</param>
    /// <param name="entityType">Addressables のプレハブキー。</param>
    /// <param name="sessionId">プレイヤーエンティティの場合のみセッション ID。NPC は空文字列。</param>
    private void SendGhostUpdate(int entityId, string entityType, string sessionId)
    {
        GameObject obj = NetworkEntityManager.GetEntity(entityId);
        if (obj == null)
            return;

        Vector3 position = obj.transform.position;
        Vector3 velocity = Vector3.zero;
        if (obj.TryGetComponent(out PlayerMovement movement))
            velocity = movement.Velocity;
        else if (obj.TryGetComponent(out INpcVelocitySource velocitySource))
            velocity = velocitySource.Velocity;

        // ゴースト配信は broadcastIntervalSec ごとに「自ゾーンのエンティティ全件」を一度に流すので、
        // 毎回作ると数フレームおきに人数ぶんのバーストになる。送信は同期に完結するため使い回せる。
        EntityGhostUpdatePacket packet = _reusableGhostUpdate;
        packet.SourceZoneId = _connector.ZoneIntId;
        packet.SourceZoneManagerId = _broadcastSourceManagerId;
        packet.SourceZoneGeneration = _broadcastSourceGeneration;
        AssignUpdateStreamVersion(entityId, obj, packet);
        packet.EntityId = entityId;
        packet.SnapshotSequence = _connector.GetMovementSnapshotSequence(entityId);
        packet.SessionId = sessionId;
        packet.EntityType = entityType;
        packet.X = position.x;
        packet.Y = position.y;
        packet.Z = position.z;
        packet.VelocityX = velocity.x;
        packet.VelocityY = velocity.y;
        packet.VelocityZ = velocity.z;

        _connector.SendControlToGateways(packet);
        _currentBroadcastIds.Add(entityId);
    }

    private void AssignUpdateStreamVersion(int entityId, GameObject obj, EntityGhostUpdatePacket packet)
    {
        GhostStreamVersion version = _ownedStreamState.NextUpdate(entityId, obj);
        packet.StreamGeneration = version.Generation;
        packet.StreamSequence = version.Sequence;
    }

    private void AssignRemoveStreamVersion(int entityId, EntityGhostRemovePacket packet)
    {
        GhostStreamVersion version = _ownedStreamState.NextRemove(entityId);
        packet.StreamGeneration = version.Generation;
        packet.StreamSequence = version.Sequence;
    }

    // -------------------------------------------------------------------------
    // 受信側（他ゾーン権威エンティティのゴースト管理）
    // -------------------------------------------------------------------------

    /// <summary>
    /// 他ゾーンのエンティティ状態を受け取り、ゴーストの生成または位置更新と、可視ビューワーへの移動配信を行います。
    /// </summary>
    /// <param name="packet">受信したゴースト状態。</param>
    /// <param name="peer">中継元 Gateway の peer。</param>
    private void OnGhostUpdate(EntityGhostUpdatePacket packet, NetPeer peer)
    {
        if (_connector == null || !_connector.IsGatewayPeer(peer))
            return;

        // 複数 Gateway 経由の折り返しなどで自ゾーン発の更新が届いても無視する。
        if (packet.SourceZoneId == _connector.ZoneIntId)
            return;

        int entityId = packet.EntityId;
        var position = new Vector3(packet.X, packet.Y, packet.Z);
        var velocity = new Vector3(packet.VelocityX, packet.VelocityY, packet.VelocityZ);
        float now = Time.unscaledTime;

        // 自ゾーンで実体として参加済みのセッション（ゾーン移動で到着した本人）は、
        // 旧ゾーンからの残り配信でゴースト化しない。残っていれば即時破棄する（自己複製の防止）。
        if (!string.IsNullOrEmpty(packet.SessionId) && _connector.HasActiveSession(packet.SessionId))
        {
            RemoveGhostForSession(packet.SessionId);
            return;
        }

        GhostUpdateDecision decision = _streamState.AcceptUpdate(
            entityId,
            packet.SourceZoneId,
            packet.SourceZoneManagerId,
            packet.SourceZoneGeneration,
            packet.StreamGeneration,
            packet.StreamSequence);
        if (decision == GhostUpdateDecision.Reject)
            return;

        if (decision == GhostUpdateDecision.Heartbeat)
        {
            if (_ghosts.TryGetValue(entityId, out GhostRecord heartbeatRecord))
                heartbeatRecord.LastUpdateTime = now;
            return;
        }

        if (decision == GhostUpdateDecision.Replace)
            RemoveGhostObject(entityId);

        if (!_ghosts.TryGetValue(entityId, out GhostRecord record))
        {
            record = new GhostRecord
            {
                EntityType = packet.EntityType,
                SessionId = packet.SessionId,
                Position = position,
                Velocity = velocity,
                SnapshotSequence = packet.SnapshotSequence,
                SourceZoneManagerId = packet.SourceZoneManagerId,
                SourceZoneGeneration = packet.SourceZoneGeneration,
                StreamGeneration = packet.StreamGeneration,
                StreamSequence = packet.StreamSequence,
                LastUpdateTime = now,
            };
            _ghosts.Add(entityId, record);
            if (!string.IsNullOrEmpty(packet.SessionId))
                _ghostEntityIdBySession[packet.SessionId] = entityId;
            _ = SpawnGhostAsync(entityId, packet.EntityType, position, record);
            return;
        }

        record.Position = position;
        record.Velocity = velocity;
        record.SnapshotSequence = packet.SnapshotSequence;
        record.StreamSequence = packet.StreamSequence;
        record.LastUpdateTime = now;

        if (record.Object == null)
            return;

        record.Object.transform.position = position;
        _connector.PublishMovementUpdate(entityId, new MoveUpdatePacket
        {
            EntityId = entityId,
            SnapshotSequence = packet.SnapshotSequence,
            PositionX = position.x,
            PositionY = position.y,
            PositionZ = position.z,
            velocityX = velocity.x,
            velocityY = velocity.y,
            velocityZ = velocity.z,
        }, preserveSnapshotSequence: true);
    }

    /// <summary>
    /// 権威ゾーンからの破棄通知でゴーストを削除します。
    /// </summary>
    /// <param name="packet">受信した破棄通知。</param>
    /// <param name="peer">中継元 Gateway の peer。</param>
    private void OnGhostRemove(EntityGhostRemovePacket packet, NetPeer peer)
    {
        if (_connector == null || !_connector.IsGatewayPeer(peer))
            return;

        if (_streamState.AcceptRemove(
                packet.EntityId,
                packet.SourceZoneId,
                packet.SourceZoneManagerId,
                packet.SourceZoneGeneration,
                packet.StreamGeneration,
                packet.StreamSequence))
        {
            RemoveGhostObject(packet.EntityId);
        }
    }

    /// <summary>
    /// ゴーストの GameObject を Addressables から生成し、シミュレーション要素を止めてから
    /// エンティティ登録と興味管理登録を行います。
    /// </summary>
    /// <param name="entityId">権威ゾーンが発行した合成エンティティ ID。</param>
    /// <param name="entityType">Addressables のプレハブキー。</param>
    /// <param name="position">生成位置。</param>
    /// <returns>非同期処理を表すタスク。</returns>
    private async Task SpawnGhostAsync(
        int entityId,
        string entityType,
        Vector3 position,
        GhostRecord expectedRecord)
    {
        string expectedSourceManagerId = expectedRecord.SourceZoneManagerId;
        long expectedSourceGeneration = expectedRecord.SourceZoneGeneration;
        ulong expectedStreamGeneration = expectedRecord.StreamGeneration;
        GameObject obj = await NetworkEntitySpawner.InstantiateAsync(entityType, position);
        if (obj == null)
        {
            if (_ghosts.TryGetValue(entityId, out GhostRecord failedRecord) &&
                ReferenceEquals(failedRecord, expectedRecord))
            {
                _streamState.Retire(entityId);
                RemoveGhostObject(entityId);
            }
            return;
        }

        // await 中に破棄通知・タイムアウト・シーン破棄が起きていたら生成物を捨てる。
        if (this == null || _connector == null ||
            !_ghosts.TryGetValue(entityId, out GhostRecord record) ||
            !ReferenceEquals(record, expectedRecord) ||
            !string.Equals(record.SourceZoneManagerId, expectedSourceManagerId, System.StringComparison.Ordinal) ||
            record.SourceZoneGeneration != expectedSourceGeneration ||
            record.StreamGeneration != expectedStreamGeneration)
        {
            NetworkEntitySpawner.Release(obj);
            return;
        }

        // 想定外の ID 重複（同一 ID の実体が既に存在）はゴースト化を諦め、記録ごと破棄する。
        if (NetworkEntityManager.GetEntity(entityId) != null)
        {
            _streamState.Retire(entityId);
            RemoveGhostObject(entityId);
            NetworkEntitySpawner.Release(obj);
            return;
        }

        StripSimulationBehaviours(obj);

        record.Object = obj;
        obj.transform.position = record.Position;
        NetworkEntityManager.RegisterEntity(entityId, obj);
        _connector.RegisterGhostEntity(entityId, entityType);
        Debug.Log($"[GhostEntitySystem] Ghost spawned: entityId={entityId}, entityType={entityType}, pos={record.Position}");
    }

    /// <summary>
    /// ゴーストが自走・攻撃・物理衝突しないよう、シミュレーション系コンポーネントを停止します。
    /// 位置は権威ゾーンからの更新でのみ動かします。
    /// </summary>
    /// <param name="obj">生成したゴーストのゲームオブジェクト。</param>
    private static void StripSimulationBehaviours(GameObject obj)
    {
        if (obj.TryGetComponent(out PlayerMovement movement))
            movement.SetSimulationPaused(true);
        if (obj.TryGetComponent(out EnemyBase enemy))
            enemy.enabled = false;
        if (obj.TryGetComponent(out ProjectileMovement projectile))
            projectile.enabled = false;

        // 実プレイヤーや実 NPC の移動を物理的に妨げないよう、コライダーはすべて無効化する。
        foreach (Collider collider in obj.GetComponentsInChildren<Collider>(includeInactive: true))
            collider.enabled = false;
    }

    /// <summary>
    /// 更新が途絶えたゴーストを破棄します（権威ゾーンのクラッシュや Gateway 切断からの回復手段）。
    /// </summary>
    private void SweepTimedOutGhosts()
    {
        if (_ghosts.Count == 0)
            return;

        float now = Time.unscaledTime;
        _removalScratch.Clear();
        foreach (var pair in _ghosts)
        {
            if (now - pair.Value.LastUpdateTime > ghostTimeoutSec)
                _removalScratch.Add(pair.Key);
        }

        foreach (int entityId in _removalScratch)
        {
            RemoveGhost(entityId);
            Debug.Log($"[GhostEntitySystem] Ghost timed out: entityId={entityId}");
        }
    }

    /// <summary>
    /// 指定セッションのプレイヤーを表すゴーストを破棄します。
    /// そのセッションが実体として参加する（ゾーン移動が完了する）際、GatewayConnector から呼ばれます。
    /// </summary>
    /// <param name="sessionId">対象セッションの ID。</param>
    public void RemoveGhostForSession(string sessionId)
    {
        if (!string.IsNullOrEmpty(sessionId) &&
            _ghostEntityIdBySession.TryGetValue(sessionId, out int entityId))
        {
            RemoveGhost(entityId);
        }
    }

    /// <summary>
    /// ゴーストを興味管理・エンティティ登録から外して破棄します。
    /// 生成完了前（Object が null）の場合は記録だけ消し、生成完了時の検証で生成物が解放されます。
    /// </summary>
    /// <param name="entityId">対象を識別する ID。</param>
    private void RemoveGhost(int entityId)
    {
        _streamState.Retire(entityId);
        RemoveGhostObject(entityId);
    }

    private void RemoveGhostObject(int entityId)
    {
        if (!_ghosts.Remove(entityId, out GhostRecord record))
            return;

        if (!string.IsNullOrEmpty(record.SessionId))
            _ghostEntityIdBySession.Remove(record.SessionId);

        _connector?.UnregisterGhostEntity(entityId);
        if (record.Object != null)
            NetworkEntityManager.RemoveEntity(entityId, recycle: false); // 他ゾーン産の ID は回収しない
    }

    /// <summary>
    /// シーン破棄時に全ゴーストを削除し、登録の残骸を残しません。
    /// </summary>
    private void OnDestroy()
    {
        _removalScratch.Clear();
        _removalScratch.AddRange(_ghosts.Keys);
        foreach (int entityId in _removalScratch)
            RemoveGhost(entityId);
    }
}

/// <summary>ゴースト更新の受理結果。</summary>
public enum GhostUpdateDecision
{
    Reject,
    Apply,
    Heartbeat,
    Replace,
}

public readonly struct GhostStreamVersion
{
    public GhostStreamVersion(ulong generation, ulong sequence)
    {
        Generation = generation;
        Sequence = sequence;
    }

    public ulong Generation { get; }
    public ulong Sequence { get; }
}

/// <summary>送信側のentity lifecycleごとのストリーム世代とシーケンスを管理します。</summary>
public sealed class GhostOwnedStreamState
{
    private sealed class Entry
    {
        public object LifecycleToken;
        public ulong Generation;
        public ulong Sequence;
    }

    private readonly Dictionary<int, Entry> _entries = new();
    private ulong _nextGeneration;

    public GhostOwnedStreamState(ulong generationSeed)
    {
        _nextGeneration = generationSeed;
    }

    public GhostStreamVersion NextUpdate(int entityId, object lifecycleToken)
    {
        if (lifecycleToken == null)
            throw new System.ArgumentNullException(nameof(lifecycleToken));

        if (!_entries.TryGetValue(entityId, out Entry entry) ||
            !object.ReferenceEquals(entry.LifecycleToken, lifecycleToken))
        {
            entry = new Entry
            {
                LifecycleToken = lifecycleToken,
                Generation = NextGeneration(),
            };
            _entries[entityId] = entry;
        }
        else if (entry.Sequence == ulong.MaxValue)
        {
            entry.Generation = NextGeneration();
            entry.Sequence = 0;
        }

        entry.Sequence++;
        return new GhostStreamVersion(entry.Generation, entry.Sequence);
    }

    public GhostStreamVersion NextRemove(int entityId)
    {
        if (!_entries.Remove(entityId, out Entry entry))
            return new GhostStreamVersion(NextGeneration(), 1);

        ulong removeSequence = entry.Sequence == ulong.MaxValue
            ? ulong.MaxValue
            : entry.Sequence + 1;
        return new GhostStreamVersion(entry.Generation, removeSequence);
    }

    private ulong NextGeneration() => unchecked(++_nextGeneration);
}

/// <summary>
/// ゴースト表示オブジェクトから独立したストリーム順序管理。
/// remove後もtombstoneを残し、同じストリーム世代の遅延updateによる復活を防ぎます。
/// </summary>
public sealed class GhostStreamState
{
    private readonly struct SourceEpoch : System.IEquatable<SourceEpoch>
    {
        public SourceEpoch(string managerId, long generation)
        {
            ManagerId = managerId;
            Generation = generation;
        }

        public string ManagerId { get; }
        public long Generation { get; }

        public bool Equals(SourceEpoch other) =>
            Generation == other.Generation &&
            string.Equals(ManagerId, other.ManagerId, System.StringComparison.Ordinal);

        public override bool Equals(object obj) => obj is SourceEpoch other && Equals(other);
        public override int GetHashCode() => System.HashCode.Combine(ManagerId, Generation);
    }

    private sealed class EntityVersion
    {
        public int SourceZoneId;
        public SourceEpoch Source;
        public ulong StreamGeneration;
        public ulong StreamSequence;
        public bool Removed;
    }

    private readonly Dictionary<int, SourceEpoch> _activeSourceByZone = new();
    private readonly HashSet<string> _retiredSourceManagerIds = new(System.StringComparer.Ordinal);
    private readonly Dictionary<int, EntityVersion> _versions = new();

    public GhostUpdateDecision AcceptUpdate(
        int entityId,
        int sourceZoneId,
        string sourceManagerId,
        long sourceGeneration,
        ulong streamGeneration,
        ulong streamSequence)
    {
        if (!TryAcceptSource(sourceZoneId, sourceManagerId, sourceGeneration))
        {
            return GhostUpdateDecision.Reject;
        }

        var source = new SourceEpoch(sourceManagerId, sourceGeneration);
        if (!_versions.TryGetValue(entityId, out EntityVersion current))
        {
            _versions[entityId] = NewVersion(sourceZoneId, source, streamGeneration, streamSequence);
            return GhostUpdateDecision.Apply;
        }

        if (current.SourceZoneId != sourceZoneId)
            return GhostUpdateDecision.Reject;

        if (!current.Source.Equals(source))
        {
            if (_retiredSourceManagerIds.Contains(source.ManagerId))
                return GhostUpdateDecision.Reject;

            _versions[entityId] = NewVersion(sourceZoneId, source, streamGeneration, streamSequence);
            return GhostUpdateDecision.Replace;
        }

        if (streamGeneration != current.StreamGeneration)
        {
            if (!IsNewerCounter(streamGeneration, current.StreamGeneration))
                return GhostUpdateDecision.Reject;
            _versions[entityId] = NewVersion(sourceZoneId, source, streamGeneration, streamSequence);
            return GhostUpdateDecision.Replace;
        }

        if (current.Removed ||
            (streamSequence != current.StreamSequence &&
             !IsNewerCounter(streamSequence, current.StreamSequence)))
            return GhostUpdateDecision.Reject;

        if (streamSequence == current.StreamSequence)
            return GhostUpdateDecision.Heartbeat;

        current.StreamSequence = streamSequence;
        return GhostUpdateDecision.Apply;
    }

    public bool AcceptRemove(
        int entityId,
        int sourceZoneId,
        string sourceManagerId,
        long sourceGeneration,
        ulong streamGeneration,
        ulong streamSequence)
    {
        if (!_versions.TryGetValue(entityId, out EntityVersion current) || current.Removed)
            return false;

        var source = new SourceEpoch(sourceManagerId, sourceGeneration);
        if (!IsActiveSource(sourceZoneId, source) ||
            current.SourceZoneId != sourceZoneId ||
            !current.Source.Equals(source) ||
            current.StreamGeneration != streamGeneration ||
            (streamSequence != current.StreamSequence &&
             !IsNewerCounter(streamSequence, current.StreamSequence)))
        {
            return false;
        }

        current.StreamSequence = streamSequence;
        current.Removed = true;
        return true;
    }

    public void Retire(int entityId)
    {
        if (_versions.TryGetValue(entityId, out EntityVersion current))
            current.Removed = true;
    }

    public static bool IsNewerCounter(ulong candidate, ulong current) =>
        candidate != current && unchecked(candidate - current) < (1UL << 63);

    private bool IsActiveSource(int sourceZoneId, SourceEpoch source) =>
        _activeSourceByZone.TryGetValue(sourceZoneId, out SourceEpoch active) && active.Equals(source);

    private bool TryAcceptSource(int sourceZoneId, string managerId, long generation)
    {
        if (sourceZoneId < 0 || string.IsNullOrEmpty(managerId) || generation <= 0)
            return false;

        var candidate = new SourceEpoch(managerId, generation);
        if (_retiredSourceManagerIds.Contains(managerId))
            return false;

        if (!_activeSourceByZone.TryGetValue(sourceZoneId, out SourceEpoch active))
        {
            _activeSourceByZone[sourceZoneId] = candidate;
            return true;
        }

        if (active.Equals(candidate))
            return true;

        if (string.Equals(active.ManagerId, candidate.ManagerId, System.StringComparison.Ordinal))
        {
            if (candidate.Generation <= active.Generation)
                return false;

            _activeSourceByZone[sourceZoneId] = candidate;
            return true;
        }

        _retiredSourceManagerIds.Add(active.ManagerId);
        _activeSourceByZone[sourceZoneId] = candidate;
        return true;
    }

    private static EntityVersion NewVersion(
        int sourceZoneId,
        SourceEpoch source,
        ulong streamGeneration,
        ulong streamSequence)
    {
        return new EntityVersion
        {
            SourceZoneId = sourceZoneId,
            Source = source,
            StreamGeneration = streamGeneration,
            StreamSequence = streamSequence,
        };
    }
}
