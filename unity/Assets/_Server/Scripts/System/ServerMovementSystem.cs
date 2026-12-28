using UnityEngine;
using LiteNetLib;
using NetworkPackets.Movement;
using LiteNetLib.Utils;
using System.Collections.Generic;
#if DEVELOPMENT_BUILD
using System.Reflection;
#endif

// NetworkSendQueue (DefaultExecutionOrder=0) より先に LateUpdate を走らせ、
// キューに積んだパケットを同フレーム内に確実に送信させる。
[DefaultExecutionOrder(-1)]
public class ServerMovementSystem : MonoBehaviour, INetworkPacketHandler
{
    private const float InputTimeoutSec = 0.2f;

    [Header("Fall Recovery")]
    [Tooltip("編集用シーンに配置したプレイヤースポーンマーカー。実行時とビルド時に設定を焼き込んで削除します。")]
    [SerializeField] private PlayerSpawnPoint _spawnPoint;
    [SerializeField, HideInInspector] private Vector3 _bakedSpawnPosition;
    [SerializeField, HideInInspector] private float _fallThresholdY = PlayerFallRecovery.DefaultFallThresholdY;
    [SerializeField, HideInInspector] private bool _hasBakedSpawnPosition;
    private Vector3 _coordinateOriginTranslation;

    // 入力を受けたエンティティを記録し、LateUpdate() で送信する。
    // PlayerMovement.Update() が先に走って位置を確定させてから送信するため。
    //
    // MoveUpdatePacket の配信は入力パケットの到着レートに依存しない不変条件を保つため、
    // 入力を受けたエンティティは「静止するまで」この集合に留まり、毎 LateUpdate で配信され続ける
    // （クライアントの入力送信間引きにより、落下中・慣性移動中でも入力パケットが届かないフレームがあるため）。
    private readonly HashSet<int> activeBroadcastEntities = new();

    // 直近に受信した入力が実質ゼロ（移動もジャンプもなし）だったかどうか。静止判定に使う。
    private readonly Dictionary<int, bool> lastInputWasZero = new();
    // Unreliable の未着をゼロ入力と誤認しないよう水平入力とダッシュ状態を保持し、ジャンプは受信時のエッジとして扱う。
    private readonly Dictionary<int, Vector2> heldHorizontalInputs = new();
    private readonly Dictionary<int, bool> heldSprintInputs = new();
    private readonly Dictionary<int, float> lastInputReceivedTimes = new();
    private readonly List<int> _activePlayerEntityIds = new();
    private GatewayConnector gatewayConnector;
#if DEVELOPMENT_BUILD
    private static readonly FieldInfo CurrentInputField = typeof(PlayerMovement).GetField(
        "currentInput", BindingFlags.Instance | BindingFlags.NonPublic);
    private readonly List<int> _movementTraceEntityIds = new();
    private string _movementTraceEntityFilter;
    private float _nextMovementTraceTime;
#endif

    /// <summary>
    /// Server の初期化順にかかわらず移動入力を受信できるよう、可能な時点でハンドラー登録を試みます。
    /// </summary>
    private void Awake()
    {
#if UNITY_EDITOR
        CacheSpawnConfigurationAndRemoveMarker();
#endif
        RegisterWithNetworkManager();
        gatewayConnector = FindFirstObjectByType<GatewayConnector>();
#if DEVELOPMENT_BUILD
        // Explicit development CLI opt-in: "all" or a decimal entity ID.
        _movementTraceEntityFilter = LaunchArgs.GetString("-starterTownStage4MovementTraceEntity", string.Empty);
#endif
    }

#if UNITY_EDITOR
    /// <summary>
    /// Editor実行中に編集用マーカーを残さず設定だけを利用できるよう、削除前に値を焼き込みます。
    /// </summary>
    private void CacheSpawnConfigurationAndRemoveMarker()
    {
        if (_spawnPoint == null)
            return;

        if (!TryValidateEditorSpawnPointReference(out string referenceValidationError))
        {
            Debug.LogError(
                $"[ServerMovementSystem] Invalid PlayerSpawnPoint reference: {referenceValidationError}",
                this);
            return;
        }

        GameObject spawnPointObject = _spawnPoint.gameObject;
        if (transform.IsChildOf(spawnPointObject.transform))
        {
            Debug.LogError(
                "[ServerMovementSystem] PlayerSpawnPoint must not contain the ServerMovementSystem.",
                this);
            return;
        }

        if (!PlayerSpawnConfigurationValidator.TryValidate(
                _spawnPoint.Position,
                _spawnPoint.FallThresholdY,
                out string validationError))
        {
            Debug.LogError(
                $"[ServerMovementSystem] Invalid PlayerSpawnPoint '{_spawnPoint.name}': {validationError}",
                _spawnPoint);
            return;
        }

        BakeSpawnConfiguration(_spawnPoint.Position, _spawnPoint.FallThresholdY);
        _spawnPoint = null;
        Destroy(spawnPointObject);
    }

    private bool TryValidateEditorSpawnPointReference(out string validationError)
    {
        var sceneSpawnPoints = new List<PlayerSpawnPoint>();
        foreach (GameObject root in gameObject.scene.GetRootGameObjects())
            sceneSpawnPoints.AddRange(root.GetComponentsInChildren<PlayerSpawnPoint>(true));

        if (sceneSpawnPoints.Count > 1)
        {
            validationError =
                $"Scene '{gameObject.scene.path}' must contain at most one PlayerSpawnPoint; " +
                $"found {sceneSpawnPoints.Count}.";
            return false;
        }

        if (_spawnPoint.gameObject.scene != gameObject.scene)
        {
            validationError =
                $"PlayerSpawnPoint '{_spawnPoint.name}' must belong to the same Scene as " +
                $"'{name}'.";
            return false;
        }

        if (sceneSpawnPoints.Count != 1 || sceneSpawnPoints[0] != _spawnPoint)
        {
            validationError =
                "The referenced PlayerSpawnPoint must be the unique PlayerSpawnPoint in this Scene.";
            return false;
        }

        validationError = null;
        return true;
    }
#endif

    private void BakeSpawnConfiguration(Vector3 position, float fallThresholdY)
    {
        _bakedSpawnPosition = position;
        _fallThresholdY = fallThresholdY + _coordinateOriginTranslation.y;
        _hasBakedSpawnPosition = true;
    }

    private void ClearBakedSpawnPosition()
    {
        _bakedSpawnPosition = default;
        _fallThresholdY = PlayerFallRecovery.DefaultFallThresholdY;
        _hasBakedSpawnPosition = false;
    }

    /// <summary>
    /// 起動時の scene rebase 後も、scene に焼き込まれた復帰地点と落下閾値を同じ local frame に保つ。
    /// </summary>
    public void ApplyCoordinateOrigin(Vector3 translation)
    {
        _coordinateOriginTranslation = translation;
        if (_hasBakedSpawnPosition)
            _bakedSpawnPosition += translation;
        _fallThresholdY += translation.y;
    }

#if UNITY_EDITOR
    public PlayerSpawnPoint SpawnPointForEditor => _spawnPoint;

    /// <summary>
    /// 変換・ビルド対象シーンのスポーンマーカーを割り当てます。
    /// </summary>
    public void AssignSpawnPointForEditor(PlayerSpawnPoint spawnPoint)
    {
        _spawnPoint = spawnPoint;
    }

    /// <summary>
    /// ビルド対象シーンへスポーン設定を焼き込みます。
    /// </summary>
    public void BakeSpawnPointForBuild(PlayerSpawnPoint spawnPoint)
    {
        _spawnPoint = spawnPoint;
        if (spawnPoint == null)
        {
            ClearBakedSpawnPosition();
            return;
        }

        BakeSpawnConfiguration(spawnPoint.Position, spawnPoint.FallThresholdY);
    }
#endif

    /// <summary>
    /// Awake 時に Server が見つからなかった場合へ備え、シーン開始後に登録を再試行します。
    /// </summary>
    private void Start()
    {
        RegisterWithNetworkManager();
        gatewayConnector ??= FindFirstObjectByType<GatewayConnector>();
    }

    /// <summary>
    /// 現在の Server を検索し、移動入力パケットの受信先として自身を追加します。
    /// </summary>
    private void RegisterWithNetworkManager()
    {
        FindFirstObjectByType<Server>()?.AddPacketHandler(this);
    }

    private void Update()
    {
        if (activeBroadcastEntities.Count == 0)
        {
#if DEVELOPMENT_BUILD
            TraceMovementState();
#endif
            return;
        }

        using var phase = ZoneServerMetrics.MeasureFramePhase(ZoneFramePhase.MovementInput);

        List<int> staleEntities = null;

        foreach (int entityId in activeBroadcastEntities)
        {
            GameObject obj = NetworkEntityManager.GetEntity(entityId);
            if (obj == null ||
                !obj.TryGetComponent(out PlayerMovement movement) ||
                !heldHorizontalInputs.TryGetValue(entityId, out Vector2 input))
            {
                (staleEntities ??= new List<int>()).Add(entityId);
                continue;
            }

            // 死亡〜復帰待機中は、直前に保持した入力でも位置を進めない。
            // ZoneBoundaryTrigger をまたぐと転送元の復帰予約が失われるため、ここが権威側の停止点になる。
            if (obj.TryGetComponent(out EntityHealth health) && health.IsDead)
            {
                movement.SetInput(0f, 0f, false, false);
                heldHorizontalInputs[entityId] = Vector2.zero;
                heldSprintInputs[entityId] = false;
                lastInputWasZero[entityId] = true;
                continue;
            }

            if (!lastInputReceivedTimes.TryGetValue(entityId, out float receivedAt) ||
                Time.unscaledTime - receivedAt >= InputTimeoutSec)
            {
                input = Vector2.zero;
                heldHorizontalInputs[entityId] = input;
                heldSprintInputs[entityId] = false;
                lastInputWasZero[entityId] = true;
            }

            bool sprint = heldSprintInputs.TryGetValue(entityId, out bool heldSprint) && heldSprint;
            movement.SetInput(input.x, input.y, false, sprint);
        }

#if DEVELOPMENT_BUILD
        TraceMovementState();
#endif
        if (staleEntities == null) return;

        foreach (int entityId in staleEntities)
        {
            RemoveTrackedEntity(entityId);
        }
    }

    /// <summary>
    /// クライアントから届く移動入力を、サーバー権威の PlayerMovement へ渡す処理に割り当てます。
    /// </summary>
    /// <param name="processor">パケットを処理するプロセッサ。</param>
    public void RegisterPacketHandlers(NetPacketProcessor processor)
    {
        processor.SubscribeReusable<MoveInputPacket>(OnMoveInputReceived);
    }

    /// <summary>
    /// 指定エンティティについて、タイムアウト前の最新移動入力が保持されていれば取得します。
    /// ゾーン遷移ドレイン完了時の入力スナップショット引き継ぎに使用します。
    /// </summary>
    public bool TryGetTrackedInputState(int entityId, out Vector2 horizontalInput, out bool isSprinting)
    {
        if (lastInputReceivedTimes.TryGetValue(entityId, out float receivedAt) &&
            Time.unscaledTime - receivedAt < InputTimeoutSec &&
            heldHorizontalInputs.TryGetValue(entityId, out horizontalInput))
        {
            isSprinting = heldSprintInputs.TryGetValue(entityId, out bool heldSprint) && heldSprint;
            return true;
        }

        horizontalInput = Vector2.zero;
        isSprinting = false;
        return false;
    }

    /// <summary>
    /// ゾーン遷移直後に旧ゾーンから引き継いだ入力状態をシードし、
    /// クライアントからの次フレーム入力到達前に減速ブレーキがかかるのを防ぎます。
    /// </summary>
    public void SeedTransferredInputState(int entityId, Vector2 horizontalInput, bool isSprinting)
    {
        if (!float.IsFinite(horizontalInput.x) || !float.IsFinite(horizontalInput.y))
            return;

        heldHorizontalInputs[entityId] = horizontalInput;
        heldSprintInputs[entityId] = isSprinting;
        lastInputReceivedTimes[entityId] = Time.unscaledTime;
        lastInputWasZero[entityId] = horizontalInput.sqrMagnitude <= 0.0001f;
        activeBroadcastEntities.Add(entityId);
    }

    /// <summary>
    /// 対象エンティティへ最新入力を設定し、シミュレーション後の座標を同フレーム末尾に配信する対象として記録します。
    /// </summary>
    /// <param name="packet">処理対象のパケット。</param>
    public void OnMoveInputReceived(MoveInputPacket packet)
    {
        int entityId = packet.EntityId;
        GameObject obj = NetworkEntityManager.GetEntity(entityId);

        if (obj == null && gatewayConnector != null &&
            gatewayConnector.TryResolvePreviousEntityId(entityId, out int currentId))
        {
            ThrottledLog.Info(entityId, $"[ServerMovementSystem] Fallback: old entityId={entityId} → current={currentId}");
            entityId = currentId;
            obj = NetworkEntityManager.GetEntity(entityId);
        }

        if (obj == null)
        {
            ThrottledLog.Warn(packet.EntityId, $"[ServerMovementSystem] Dropped MoveInput: entityId={packet.EntityId} not found");
            return;
        }
        if (!obj.TryGetComponent(out PlayerMovement movement)) return;
        if (obj.TryGetComponent(out EntityHealth health) && health.IsDead)
        {
            movement.SetInput(0f, 0f, false, false);
            heldHorizontalInputs[entityId] = Vector2.zero;
            heldSprintInputs[entityId] = false;
            lastInputWasZero[entityId] = true;
            return;
        }

        var horizontalInput = new Vector2(packet.InputX, packet.InputY);
        heldHorizontalInputs[entityId] = horizontalInput;
        heldSprintInputs[entityId] = packet.IsSprinting;
        lastInputReceivedTimes[entityId] = Time.unscaledTime;
        movement.SetInput(horizontalInput.x, horizontalInput.y, packet.IsJumping, packet.IsSprinting);
        activeBroadcastEntities.Add(entityId);
        lastInputWasZero[entityId] = packet.InputX == 0f && packet.InputY == 0f && !packet.IsJumping;
    }

    /// <summary>
    /// PlayerMovement が入力を反映した後の座標と速度を収集し、アクティブ集合の全エンティティへ毎フレーム配信します。
    /// エンティティが接地・無入力・速度ほぼゼロで静止したと判定できたら、最後に 1 回配信してから集合を抜けます
    /// （静止直前の最終位置が可視ビューワーに取り残されないようにするため）。
    /// </summary>
    /// <summary>
    /// 毎フレームの移動配信で使い回すパケット。配信は同期に完結するので、
    /// 呼び出しから戻った時点で中身は保持されていない。
    /// </summary>
    private readonly MoveUpdatePacket _reusableMovePacket = new();

    private void LateUpdate()
    {
        RecoverFallenPlayers();
        EmitFullTickPositions();

        if (activeBroadcastEntities.Count == 0) return;

        using var phase = ZoneServerMetrics.MeasureFramePhase(ZoneFramePhase.MovementPublish);

        List<int> settledEntities = null;

        foreach (int entityId in activeBroadcastEntities)
        {
            GameObject obj = NetworkEntityManager.GetEntity(entityId);
            if (obj == null || !obj.TryGetComponent(out PlayerMovement movement))
            {
                (settledEntities ??= new List<int>()).Add(entityId);
                continue;
            }

            // 毎フレーム・エンティティごとに作ると、340 人で毎秒 1 万個になる。
            // PublishMovementUpdate は同期に書き切るので 1 個を詰め替えて使う。
            Vector3 position = obj.transform.position;
            MoveUpdatePacket packet = _reusableMovePacket;
            packet.EntityId  = entityId;
            packet.PositionX = position.x;
            packet.PositionY = position.y;
            packet.PositionZ = position.z;
            packet.velocityX = movement.Velocity.x;
            packet.velocityY = movement.Velocity.y;
            packet.velocityZ = movement.Velocity.z;

            bool inputIsZero = !lastInputWasZero.TryGetValue(entityId, out bool zero) || zero;
            bool isSettled = movement.IsGrounded && movement.Velocity.sqrMagnitude < 0.0001f && inputIsZero;

            gatewayConnector ??= FindFirstObjectByType<GatewayConnector>();
            // 静止直前の最終配信は距離ティアによる間引きを無視し、全可視ビューワーへ確実に届ける。
            gatewayConnector?.PublishMovementUpdate(entityId, packet, forceSend: isSettled);

            if (isSettled)
                (settledEntities ??= new List<int>()).Add(entityId);
        }

        if (settledEntities == null) return;

        foreach (int entityId in settledEntities)
        {
            RemoveTrackedEntity(entityId);
        }
    }

    /// <summary>
    /// 入力状態に依存せずアクティブなプレイヤーを走査し、落下したプレイヤーをスポーン地点へ戻します。
    /// </summary>
    private void RecoverFallenPlayers()
    {
        if (!_hasBakedSpawnPosition)
            return;

        gatewayConnector ??= FindFirstObjectByType<GatewayConnector>();
        if (gatewayConnector == null)
            return;

        gatewayConnector.CopyActivePlayerEntityIdsTo(_activePlayerEntityIds);
        Vector3 spawnPosition = _bakedSpawnPosition;

        foreach (int entityId in _activePlayerEntityIds)
        {
            GameObject obj = NetworkEntityManager.GetEntity(entityId);
            if (obj == null || !obj.TryGetComponent(out PlayerMovement movement) ||
                !PlayerFallRecovery.TryRecover(movement, spawnPosition, _fallThresholdY))
                continue;

            gatewayConnector.PublishMovementUpdate(entityId, new MoveUpdatePacket
            {
                EntityId = entityId,
                PositionX = spawnPosition.x,
                PositionY = spawnPosition.y,
                PositionZ = spawnPosition.z,
                velocityX = movement.Velocity.x,
                velocityY = movement.Velocity.y,
                velocityZ = movement.Velocity.z,
            }, forceSend: true);
        }
    }

    private static readonly string MovementLogServerId = Seamless.Logging.SeamlessEventLog.ResolveServerId("zoneserver");
    private static readonly string DefaultFullTargetsPath =
        System.Environment.GetEnvironmentVariable("SEAMLESS_FULL_TARGETS_PATH") ?? "/etc/seamless/full-targets.json";
    private readonly List<int> _fullTraceEntityIds = new List<int>();

    private void EmitFullTickPositions()
    {
        Seamless.Logging.FullTargetRegistry.Shared.PollFileIfDue(DefaultFullTargetsPath);
        if (!Seamless.Logging.FullTargetRegistry.Shared.HasAnyTargets)
            return;

        gatewayConnector ??= FindFirstObjectByType<GatewayConnector>();
        if (gatewayConnector == null)
            return;

        gatewayConnector.CopyActivePlayerEntityIdsTo(_fullTraceEntityIds);
        for (int i = 0; i < _fullTraceEntityIds.Count; i++)
        {
            int entityId = _fullTraceEntityIds[i];
            if (!gatewayConnector.TryGetSessionId(entityId, out string sessionId) ||
                gatewayConnector.IsSessionPrewarmed(sessionId) ||
                !gatewayConnector.TryGetEntityId(sessionId, out int currentEntity) || currentEntity != entityId ||
                !gatewayConnector.TryGetUserId(sessionId, out string playerId))
            {
                continue;
            }

            if (!Seamless.Logging.FullTargetRegistry.Shared.IsActive(playerId))
                continue;

            GameObject obj = NetworkEntityManager.GetEntity(entityId);
            if (obj == null || !obj.TryGetComponent(out PlayerMovement movement))
                continue;

            TryEmitTickPositionForPlayer(
                Seamless.Logging.FullTargetRegistry.Shared,
                playerId,
                sessionId,
                entityId,
                obj.transform.position,
                movement.Velocity);
        }
    }

    internal static bool TryEmitTickPositionForPlayer(
        Seamless.Logging.FullTargetRegistry registry,
        string playerId,
        string sessionId,
        int entityId,
        Vector3 position,
        Vector3 velocity,
        System.DateTimeOffset? nowUtc = null,
        System.Action<string> sink = null)
    {
        if (registry == null || !registry.IsActive(playerId, nowUtc))
            return false;

        try
        {
            Seamless.Logging.SeamlessEventLog.WriteFull(
                source: "zoneserver",
                serverId: MovementLogServerId,
                eventName: "Zone.TickPosition",
                outcome: "sampled",
                playerId: playerId,
                sessionId: sessionId,
                timestampUtc: nowUtc,
                populateExtraFields: extra =>
                {
                    extra["entityId"] = entityId;
                    extra["x"] = position.x;
                    extra["y"] = position.y;
                    extra["z"] = position.z;
                    extra["vx"] = velocity.x;
                    extra["vy"] = velocity.y;
                    extra["vz"] = velocity.z;
                },
                sink: sink);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void RemoveTrackedEntity(int entityId)
    {
        activeBroadcastEntities.Remove(entityId);
        lastInputWasZero.Remove(entityId);
        heldHorizontalInputs.Remove(entityId);
        heldSprintInputs.Remove(entityId);
        lastInputReceivedTimes.Remove(entityId);
    }

#if DEVELOPMENT_BUILD
    private void TraceMovementState()
    {
        if (string.IsNullOrEmpty(_movementTraceEntityFilter) ||
            Time.unscaledTime < _nextMovementTraceTime)
            return;
        _nextMovementTraceTime = Time.unscaledTime + 1f;

        try
        {
            gatewayConnector ??= FindFirstObjectByType<GatewayConnector>();
            if (gatewayConnector == null) return;
            gatewayConnector.CopyActivePlayerEntityIdsTo(_movementTraceEntityIds);
            foreach (int entityId in _movementTraceEntityIds)
            {
                if (!string.Equals(_movementTraceEntityFilter, "all", System.StringComparison.OrdinalIgnoreCase) &&
                    (!int.TryParse(_movementTraceEntityFilter, out int requestedEntityId) || requestedEntityId != entityId))
                    continue;

                GameObject obj = NetworkEntityManager.GetEntity(entityId);
                if (obj == null || !obj.TryGetComponent(out PlayerMovement movement)) continue;
                bool received = lastInputReceivedTimes.TryGetValue(entityId, out float receivedAt);
                Vector2 held = heldHorizontalInputs.TryGetValue(entityId, out Vector2 value) ? value : Vector2.zero;
                Vector2 queued = CurrentInputField?.GetValue(movement) is Vector2 input ? input : Vector2.zero;
                Vector3 position = obj.transform.position;
                Vector3 velocity = movement.Velocity;
                Debug.Log($"STAGE4_MOVEMENT_TRACE utc={System.DateTime.UtcNow:O} entity={entityId} " +
                    $"tracked={activeBroadcastEntities.Contains(entityId)} activeSelf={obj.activeSelf} " +
                    $"activeInHierarchy={obj.activeInHierarchy} movementEnabled={movement.enabled} inputReceived={received} " +
                    $"inputAge={(received ? Time.unscaledTime - receivedAt : -1f):F3} " +
                    $"held=({held.x:F3},{held.y:F3}) queued=({queued.x:F3},{queued.y:F3}) " +
                    $"paused={movement.SimulationPaused} grounded={movement.IsGrounded} " +
                    $"position=({position.x:F3},{position.y:F3},{position.z:F3}) " +
                    $"velocity=({velocity.x:F3},{velocity.y:F3},{velocity.z:F3})");
            }
        }
        catch (System.Exception) { /* Development diagnostics must not affect movement. */ }
    }
#endif
}
