using UnityEngine;
using NetworkPackets.Movement;
using LiteNetLib.Utils;
using System.Collections.Generic;

/// <summary>
/// クライアント側でのエンティティの移動を処理・反映するシステムクラス。
/// </summary>
public class ClientMovementSystem : MonoBehaviour, INetworkPacketHandler
{
    [Header("Server Reconciliation")]
    [SerializeField] private float smoothingTime = 0.08f;
    [SerializeField] private float localCorrectionTime = 0.12f;
    [SerializeField] private float localCorrectionDeadZone = 0.12f;
    [SerializeField] private float extrapolationTime = 0.04f;
    [SerializeField] private float snapDistance = 4f;
    [SerializeField] private float transferCorrectionGraceTime = 0.18f;
    [SerializeField] private float transferCorrectionBlendTime = 0.8f;
    [SerializeField] private float transferCorrectionTime = 0.35f;
    [SerializeField] private float transferCorrectionMaxSpeed = 3f;

    private readonly Dictionary<int, MoveState> moveStates = new();
    private readonly MovementSnapshotSequenceState snapshotSequences = new();
    private readonly Dictionary<int, float> correctionSuppressedUntil = new();
    private readonly Dictionary<int, float> correctionBlendUntil = new();
    private Client client;
    private float remoteSmoothingTime;
    private float remoteExtrapolationTime;

    private class MoveState
    {
        public Vector3 TargetPosition;
        public Vector3 ServerVelocity;
        public Vector3 SmoothVelocity;
        public bool HasTarget;
    }

    /// <summary>
    /// オブジェクトの初期化処理。ネットワークマネージャーへのハンドラー登録を試みます。
    /// </summary>
    private void Awake()
    {
        SetInterpolationDelayMilliseconds(ClientSettingsService.Instance?.GetSettingValue(ClientSettingId.InterpolationDelay) ?? smoothingTime * 1000f);
        RegisterWithNetworkManager();
    }

    /// <summary>
    /// コンポーネントの開始処理。念のため再度ネットワークマネージャーへの登録を行います。
    /// </summary>
    private void Start()
    {
        RegisterWithNetworkManager();
    }

    /// <summary>
    /// クライアントのネットワークマネージャーを検索し、パケットハンドラーとして自身を登録します。
    /// </summary>
    private void RegisterWithNetworkManager()
    {
        client = FindFirstObjectByType<Client>();
        client?.AddPacketHandler(this);
    }

    /// <summary>
    /// 移動更新用のパケットハンドラーをプロセッサに購読（Subscribe）させます。
    /// </summary>
    /// <param name="processor">パケットプロセッサ</param>
    public void RegisterPacketHandlers(NetPacketProcessor processor)
    {
        processor.SubscribeReusable<MoveUpdatePacket>(OnMoveUpdateReceived);
    }

    /// <summary>
    /// サーバーから移動更新パケットを受信した際に呼び出され、対象エンティティの座標を更新します。
    /// </summary>
    /// <param name="packet">受信した移動更新パケット</param>
    public void OnMoveUpdateReceived(MoveUpdatePacket packet)
    {
        GameObject obj = NetworkEntityManager.GetEntity(packet.EntityId);
        // スポーンの非同期生成が完了する前に更新が届くと null になりうるので無視する
        if (obj == null)
        {
            return;
        }

        if (!snapshotSequences.TryAccept(packet.EntityId, packet.SnapshotSequence))
            return;

        if (!moveStates.TryGetValue(packet.EntityId, out MoveState state))
        {
            state = new MoveState();
            moveStates.Add(packet.EntityId, state);
        }

        if (IsCorrectionSuppressed(packet.EntityId) && IsLocalEntity(packet.EntityId))
        {
            state.TargetPosition = obj.transform.position;
            state.ServerVelocity = Vector3.zero;
            state.SmoothVelocity = Vector3.zero;
            state.HasTarget = true;
            return;
        }

        state.TargetPosition = new Vector3(packet.PositionX, packet.PositionY, packet.PositionZ);
        state.ServerVelocity = new Vector3(packet.velocityX, packet.velocityY, packet.velocityZ);

        if (!state.HasTarget)
        {
            if (!IsLocalEntity(packet.EntityId))
            {
                obj.transform.position = state.TargetPosition;
            }

            state.HasTarget = true;
            state.SmoothVelocity = Vector3.zero;
        }
    }

    /// <summary>
    /// 所有者には入力予測と段階的なサーバー補正を、リモート個体には補間・短期外挿を適用して表示位置を更新します。
    /// </summary>
    private void Update()
    {
        EnsureLocalPredictionState();

        if (moveStates.Count == 0)
        {
            return;
        }

        List<int> staleEntityIds = null;

        foreach (KeyValuePair<int, MoveState> pair in moveStates)
        {
            GameObject obj = NetworkEntityManager.GetEntity(pair.Key);
            if (obj == null)
            {
                staleEntityIds ??= new List<int>();
                staleEntityIds.Add(pair.Key);
                continue;
            }

            MoveState state = pair.Value;
            bool isLocalEntity = IsLocalEntity(pair.Key);
            if (isLocalEntity)
            {
                ApplyLocalPrediction(obj);

                if (IsCorrectionSuppressed(pair.Key))
                {
                    state.TargetPosition = obj.transform.position;
                    state.ServerVelocity = Vector3.zero;
                    state.SmoothVelocity = Vector3.zero;
                    state.HasTarget = true;
                    continue;
                }
            }

            Vector3 extrapolatedVelocity = state.ServerVelocity;
            // 接地中の ground-stick 速度だけは床下への外挿を招くため抑制する。
            // 空中下降時は遅延分を補う外挿が必要なので、鉛直速度を維持する。
            if (isLocalEntity &&
                extrapolatedVelocity.y < 0f &&
                obj.TryGetComponent(out PlayerMovement movement) &&
                movement.IsGrounded)
            {
                extrapolatedVelocity.y = 0f;
            }

            Vector3 desiredPosition = state.HasTarget
                ? state.TargetPosition + extrapolatedVelocity * (isLocalEntity ? extrapolationTime : remoteExtrapolationTime)
                : obj.transform.position;
            bool isBlendingAfterTransfer = isLocalEntity && IsCorrectionBlending(pair.Key);
            ApplyServerCorrection(obj, desiredPosition, state.TargetPosition, ref state.SmoothVelocity,
                isLocalEntity, state.HasTarget, isBlendingAfterTransfer, Time.deltaTime);
        }

        if (staleEntityIds == null)
        {
            return;
        }

        foreach (int entityId in staleEntityIds)
        {
            moveStates.Remove(entityId);
            snapshotSequences.Remove(entityId);
            correctionSuppressedUntil.Remove(entityId);
            correctionBlendUntil.Remove(entityId);
        }
    }

    /// <summary>リモート個体の補間遅延をミリ秒で設定する。ローカル予測には影響しない。</summary>
    public void SetInterpolationDelayMilliseconds(float milliseconds)
    {
        float seconds = Mathf.Clamp(milliseconds, 0f, 250f) / 1000f;
        remoteSmoothingTime = Mathf.Max(0.01f, seconds);
        remoteExtrapolationTime = Mathf.Min(extrapolationTime, seconds);
    }

    /// <summary>
    /// ゾーン移動で変わった ID の旧補間履歴を捨て、短い補正停止期間と緩やかな復帰期間を新 ID に設定します。
    /// </summary>
    /// <param name="oldEntityId">oldエンティティID。</param>
    /// <param name="newEntityId">newエンティティID。</param>
    /// <param name="position">使用する位置。</param>
    public void ResetEntityState(int oldEntityId, int newEntityId, Vector3 position)
    {
        if (oldEntityId != newEntityId)
        {
            moveStates.Remove(oldEntityId);
            snapshotSequences.Remove(oldEntityId);
            correctionSuppressedUntil.Remove(oldEntityId);
            correctionBlendUntil.Remove(oldEntityId);
        }

        moveStates[newEntityId] = new MoveState
        {
            TargetPosition = position,
            ServerVelocity = Vector3.zero,
            SmoothVelocity = Vector3.zero,
            HasTarget = true,
        };
        snapshotSequences.Remove(newEntityId);
        correctionSuppressedUntil[newEntityId] = Time.time + transferCorrectionGraceTime;
        correctionBlendUntil[newEntityId] = Time.time + transferCorrectionGraceTime + transferCorrectionBlendTime;
    }

    /// <summary>binding 適用から新 spawn 受領までの補正停止時間（秒）。通常は 1 RTT 程度で済む。</summary>
    private const float TransferBindingSuppressionSeconds = 2f;

    /// <summary>
    /// ゾーン転送の binding 適用後、新 spawn が届くまで旧 snapshot の TargetPosition への補正を停止します。
    /// 転送窓口では旧ゾーンの snapshot が止まり新ゾーンの snapshot は保留されるため、補正が
    /// 有効なままだとコ ミット前の最終位置へ引き戻され、予測との合成でフリーズ・ラバーバンドが発生する。
    /// </summary>
    public void SuppressCorrectionForPendingTransfer(int entityId)
    {
        if (entityId < 0)
            return;
        correctionSuppressedUntil[entityId] = Time.time + TransferBindingSuppressionSeconds;
    }

    /// <summary>
    /// uint の wrap-around を許容して、candidate が latest より新しいか判定します。
    /// 差が半周ちょうどの曖昧な値は古いものとして扱います。
    /// </summary>
    public static bool IsNewerSnapshotSequence(uint candidate, uint latest)
    {
        uint delta = unchecked(candidate - latest);
        return delta != 0u && delta < 0x80000000u;
    }

    /// <summary>despawn 済み entity の補間・snapshot 世代を即時に破棄します。</summary>
    public void RemoveEntityState(int entityId)
    {
        moveStates.Remove(entityId);
        snapshotSequences.Remove(entityId);
        correctionSuppressedUntil.Remove(entityId);
        correctionBlendUntil.Remove(entityId);
    }

    /// <summary>
    /// root の平行移動と同じ差分を補間キャッシュへ適用する。速度は座標差分ではないため保持する。
    /// </summary>
    public void ApplyCoordinateTranslation(Vector3 translation)
    {
        if (translation == Vector3.zero)
            return;

        foreach (MoveState state in moveStates.Values)
            state.TargetPosition += translation;
    }

    /// <summary>
    /// 転送直後の座標競合を避ける猶予中かを確認し、期限切れの管理情報をその場で削除します。
    /// </summary>
    /// <param name="entityId">対象を識別する ID。</param>
    /// <returns>条件を満たす場合は <c>true</c>、それ以外は <c>false</c>。</returns>
    private bool IsCorrectionSuppressed(int entityId)
    {
        if (!correctionSuppressedUntil.TryGetValue(entityId, out float until))
        {
            return false;
        }

        if (Time.time <= until)
        {
            return true;
        }

        correctionSuppressedUntil.Remove(entityId);
        return false;
    }

    /// <summary>
    /// 転送後の補正を速度制限付きで戻す期間内かを確認し、期限切れの管理情報を破棄します。
    /// </summary>
    /// <param name="entityId">対象を識別する ID。</param>
    /// <returns>条件を満たす場合は <c>true</c>、それ以外は <c>false</c>。</returns>
    private bool IsCorrectionBlending(int entityId)
    {
        if (!correctionBlendUntil.TryGetValue(entityId, out float until))
        {
            return false;
        }

        if (Time.time <= until)
        {
            return true;
        }

        correctionBlendUntil.Remove(entityId);
        return false;
    }

    /// <summary>
    /// 所有エンティティが確定した後に初期補間状態を追加し、サーバー更新より先にローカル予測を開始できるようにします。
    /// </summary>
    private void EnsureLocalPredictionState()
    {
        if (client == null)
        {
            client = FindFirstObjectByType<Client>();
        }

        if (client == null || !client.HasLocalEntity)
        {
            return;
        }

        if (moveStates.ContainsKey(client.LocalEntityId))
        {
            return;
        }

        GameObject localEntity = NetworkEntityManager.GetEntity(client.LocalEntityId);
        if (localEntity == null)
        {
            return;
        }

        moveStates.Add(
            client.LocalEntityId,
            new MoveState
            {
                TargetPosition = localEntity.transform.position,
                HasTarget = false,
            });
    }

    /// <summary>
    /// 現在 Client が入力送信先として保持する ID と一致するかを確認します。
    /// </summary>
    /// <param name="entityId">対象を識別する ID。</param>
    /// <returns>条件を満たす場合は <c>true</c>、それ以外は <c>false</c>。</returns>
    private bool IsLocalEntity(int entityId)
    {
        if (client == null)
        {
            client = FindFirstObjectByType<Client>();
        }

        return client != null && client.HasLocalEntity && client.LocalEntityId == entityId;
    }

    /// <summary>
    /// ローカル補正で床へわずかに食い込んだ場合、下降中に限って安全な接地位置へ戻します。
    /// </summary>
    /// <param name="entity">補正後のローカルエンティティ。</param>
    /// <param name="isLocalEntity">ローカル所有エンティティの場合は <c>true</c>。</param>
    private static void ResolveLocalGroundPenetration(GameObject entity, bool isLocalEntity, Vector3 authoritativePosition)
    {
        if (!isLocalEntity ||
            !entity.TryGetComponent(out PlayerMovement movement) ||
            movement.Velocity.y > 0f)
        {
            return;
        }

        movement.SnapToGroundNearReference(authoritativePosition.y, 0.25f);
    }

    /// <summary>水平補正の既定を保ち、カプセル一個分の階違いは正規 snapshot へ戻す。</summary>
    private void ApplyServerCorrection(GameObject entity, Vector3 desiredPosition, Vector3 authoritativePosition,
        ref Vector3 smoothVelocity, bool isLocalEntity, bool hasAuthoritativePosition, bool isBlendingAfterTransfer, float deltaTime)
    {
        float distance = Vector3.Distance(entity.transform.position, desiredPosition);
        float verticalSnapDistance = 2f;
        if (entity.TryGetComponent(out CapsuleCollider capsule))
        {
            float height = capsule.bounds.size.y;
            if (!float.IsNaN(height) && !float.IsInfinity(height) && height > localCorrectionDeadZone)
                verticalSnapDistance = height;
        }
        bool differentFloor = isLocalEntity && hasAuthoritativePosition &&
            Mathf.Abs(entity.transform.position.y - authoritativePosition.y) >= verticalSnapDistance;
        if (isLocalEntity && distance <= localCorrectionDeadZone && !differentFloor)
        {
            smoothVelocity = Vector3.zero;
            return;
        }
        if (distance >= snapDistance || differentFloor)
        {
            entity.transform.position = authoritativePosition;
            smoothVelocity = Vector3.zero;
        }
        else
        {
            entity.transform.position = Vector3.SmoothDamp(entity.transform.position, desiredPosition,
                ref smoothVelocity,
                isBlendingAfterTransfer ? transferCorrectionTime : isLocalEntity ? localCorrectionTime : remoteSmoothingTime,
                isBlendingAfterTransfer ? transferCorrectionMaxSpeed : Mathf.Infinity, deltaTime);
        }
        if (hasAuthoritativePosition)
            ResolveLocalGroundPenetration(entity, isLocalEntity, authoritativePosition);
    }

    /// <summary>
    /// 共有 PlayerMovement へ最新入力と deltaTime を渡し、サーバー応答を待たずに所有者をシミュレートします。
    /// </summary>
    /// <param name="entity">エンティティ。</param>
    private void ApplyLocalPrediction(GameObject entity)
    {
        float deltaTime = Time.deltaTime;
        if (deltaTime <= 0f || client == null)
        {
            return;
        }

        if (!entity.TryGetComponent(out PlayerMovement movement))
        {
            return;
        }

        movement.Move(
            client.CurrentMoveInput.x,
            client.CurrentMoveInput.y,
            client.CurrentJumpInput,
            client.CurrentSprintInput,
            deltaTime);
    }
}

/// <summary>entity ごとの snapshot 世代を管理し、同一 ID の再利用時に明示的にリセットできます。</summary>
public sealed class MovementSnapshotSequenceState
{
    private readonly Dictionary<int, uint> _latestByEntity = new();

    /// <summary>未受信または新しい snapshot のときだけ記録して <c>true</c> を返します。</summary>
    public bool TryAccept(int entityId, uint sequence)
    {
        if (_latestByEntity.TryGetValue(entityId, out uint latest) &&
            !ClientMovementSystem.IsNewerSnapshotSequence(sequence, latest))
        {
            return false;
        }

        _latestByEntity[entityId] = sequence;
        return true;
    }

    /// <summary>despawn・ID 再割当て時に、その entity の判定履歴を破棄します。</summary>
    public void Remove(int entityId) => _latestByEntity.Remove(entityId);
}
