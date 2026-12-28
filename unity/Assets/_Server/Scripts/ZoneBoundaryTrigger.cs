using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Server-side zone boundary trigger.
/// A transfer is requested when an entity leaves the boundary volume after having
/// entered it. The explicit overlap scan keeps this working with transform-based
/// movement and no Rigidbody.
/// </summary>
public class ZoneBoundaryTrigger : MonoBehaviour
{
    private const float BoundaryPositionToleranceMeters = 0.05f;
    private const float MinimumBoundaryScale = 0.000001f;

    [SerializeField] private string targetZoneName = string.Empty;
    [SerializeField] private Vector3 transferExitDirection = Vector3.right;
    [Tooltip("無効時は NPC を境界で収集・追跡・転送しません。プレイヤー転送には影響しません。")]
    [SerializeField] private bool allowNpcTransfer = true;
    // 転送要求を送信するための、転送 face からの最小距離です。転送方向の反対側へ抜けた場合はプレウォームを破棄し、転送要求は送信されません。
    [SerializeField] private float minExitDistance = 0.05f;

    /// <summary>
    /// 転送直後に移動先の同じ境界内へスポーンしたセッションが、最初の退出で即座に再転送されるのを防ぐための抑制リストです。
    /// </summary>
    private static readonly HashSet<string> SuppressedUntilOutside = new();

    private Collider[] overlapResults = new Collider[32];
    private readonly Dictionary<string, BoundaryContact> _insideSessions = new();
    private readonly Dictionary<int, BoundaryContact> _insideNpcEntities = new();
    private readonly HashSet<int> _suppressedNpcsUntilOutside = new();
    private readonly List<int> _npcEntityIdSnapshot = new();
    private readonly HashSet<string> _prewarmedSessions = new();

    private GatewayConnector gatewayConnecter;
    private BoxCollider triggerBoxCollider;

    private readonly struct BoundaryContact
    {
        /// <summary>
        /// 境界内で最後に確認したエンティティと位置を保存し、退出方向の判定に利用できるスナップショットを作成します。
        /// </summary>
        /// <param name="entityId">対象を識別する ID。</param>
        /// <param name="lastInsidePosition">lastInside位置。</param>
        public BoundaryContact(int entityId, Vector3 lastInsidePosition)
        {
            EntityId = entityId;
            LastInsidePosition = lastInsidePosition;
        }

        public int EntityId { get; }
        public Vector3 LastInsidePosition { get; }
    }

    /// <summary>
    /// 転送要求の送信先と境界形状を取得し、不足している必須コンポーネントを起動時に報告します。
    /// </summary>
    private void Awake()
    {
        gatewayConnecter = FindFirstObjectByType<GatewayConnector>();
        triggerBoxCollider = GetComponent<BoxCollider>();

        if (gatewayConnecter == null)
            Debug.LogError("[ZoneBoundaryTrigger] GatewayConnector was not found.");
        if (triggerBoxCollider == null)
            Debug.LogError("[ZoneBoundaryTrigger] BoxCollider was not found.");
    }

    /// <summary>
    /// Rigidbody を使わない Transform 移動でも退出を検出できるよう、境界内セッションを明示走査して前回状態と比較します。
    /// </summary>
    // FixedUpdate は毎フレーム 1〜2 回まわる。ここで作っていた一時コレクションは、境界内が空でも
    // 無条件に確保されていた（早期 return が GetTriggerStayEntities の呼び出しより後にあるため）。
    // ゾーンの GC 回収は 1 フレームに 1 回を超えていたので、常設のコレクションへ寄せて Clear で使い回す。
    private readonly HashSet<string> _currentInsideBuffer = new();
    private readonly HashSet<string> _suppressedInsideBuffer = new();
    private readonly HashSet<int> _currentNpcEntitiesBuffer = new();
    private readonly HashSet<int> _suppressedNpcEntitiesInsideBuffer = new();
    private readonly List<(string SessionId, BoundaryContact Contact)> _exitedSessionsBuffer = new();
    private readonly List<BoundaryContact> _exitedNpcEntitiesBuffer = new();
    private readonly List<string> _clearSuppressionBuffer = new();
    private readonly List<int> _clearNpcSuppressionBuffer = new();

    private void FixedUpdate()
    {
        if (gatewayConnecter == null || triggerBoxCollider == null) return;

        HashSet<string> currentInside = GetTriggerStayEntities(out HashSet<int> currentNpcEntities);
        if (_insideSessions.Count == 0 && _insideNpcEntities.Count == 0) return;

        // 退出したセッションを抽出します。
        {
            List<(string SessionId, BoundaryContact Contact)> exitedSessions = _exitedSessionsBuffer;
            exitedSessions.Clear();
            // 前回境界内に存在したセッションのうち、現在境界外に存在するセッションを抽出します。
            foreach (var kv in _insideSessions)
            {
                if (!currentInside.Contains(kv.Key))
                    exitedSessions.Add((kv.Key, kv.Value));
            }

            // 退出したセッションを処理し、転送要求を送信します。
            foreach (var exited in exitedSessions)
            {
                _insideSessions.Remove(exited.SessionId);
                if (!gatewayConnecter.TryGetEntityPosition(exited.SessionId, out Vector3 exitPosition))
                    continue;

                TryRequestTransfer(exited.SessionId, exited.Contact.EntityId, exited.Contact.LastInsidePosition, exitPosition);
            }
        }

        if (!allowNpcTransfer)
        {
            ClearNpcTransferTracking();
            return;
        }

        List<BoundaryContact> exitedNpcEntities = _exitedNpcEntitiesBuffer;
        exitedNpcEntities.Clear();
        foreach (var kv in _insideNpcEntities)
        {
            if (!currentNpcEntities.Contains(kv.Key))
                exitedNpcEntities.Add(kv.Value);
        }

        foreach (BoundaryContact contact in exitedNpcEntities)
        {
            _insideNpcEntities.Remove(contact.EntityId);
            GameObject entity = NetworkEntityManager.GetEntity(contact.EntityId);
            if (entity == null)
                continue;

            if (!TryRequestNpcTransfer(contact.EntityId, contact.LastInsidePosition, entity.transform.position))
                _insideNpcEntities[contact.EntityId] = contact;
        }
    }

    /// <summary>
    /// 転送直後に移動先の同じ境界内へスポーンしたセッションが、最初の退出で即座に再転送されるのを防ぎます。
    /// </summary>
    /// <param name="sessionId">対象セッションの ID。</param>
    public static void SuppressSessionUntilOutside(string sessionId)
    {
        if (!string.IsNullOrWhiteSpace(sessionId))
            SuppressedUntilOutside.Add(sessionId);
    }

    /// <summary>
    /// 転送先で生成した NPC が同じ境界から即座に再転送されないよう、境界外へ出るまで抑制します。
    /// </summary>
    /// <param name="entityId">転送先で新しく発行された NPC の ID。</param>
    /// <param name="spawnPosition">転送先で復元されたワールド座標。</param>
    public static void SuppressNpcUntilOutside(int entityId, Vector3 spawnPosition)
    {
        if (entityId < 0)
            return;

        foreach (ZoneBoundaryTrigger boundary in FindObjectsByType<ZoneBoundaryTrigger>(FindObjectsSortMode.None))
        {
            if (boundary.allowNpcTransfer && boundary.ContainsWorldPosition(spawnPosition))
                boundary._suppressedNpcsUntilOutside.Add(entityId);
        }
    }

    /// <summary>
    /// OverlapBox の結果をセッションまたは NPC 単位へ集約し、初回進入時のプレウォームと転送後抑制の解除を管理します。
    /// </summary>
    /// <param name="currentNpcEntities">現在境界内に存在する NPC の ID。</param>
    /// <returns>現在境界内に存在するセッションの ID。</returns>
    private HashSet<string> GetTriggerStayEntities(out HashSet<int> currentNpcEntities)
    {
        HashSet<string> currentInside = _currentInsideBuffer;
        HashSet<string> suppressedInside = _suppressedInsideBuffer;
        currentNpcEntities = _currentNpcEntitiesBuffer;
        HashSet<int> suppressedNpcEntitiesInside = _suppressedNpcEntitiesInsideBuffer;

        currentInside.Clear();
        suppressedInside.Clear();
        currentNpcEntities.Clear();
        suppressedNpcEntitiesInside.Clear();

        Vector3 center = transform.TransformPoint(triggerBoxCollider.center);
        Vector3 halfExtents = Vector3.Scale(triggerBoxCollider.size, transform.lossyScale) * 0.5f;
        // 結果が配列を埋め切った場合は容量不足の可能性があるため、拡張して全件取得できるまで再走査します。
        int count;
        while (true)
        {
            count = Physics.OverlapBoxNonAlloc(
                center,
                halfExtents,
                overlapResults,
                transform.rotation,
                ~0,
                QueryTriggerInteraction.Ignore);

            if (count < overlapResults.Length)
                break;

            overlapResults = new Collider[overlapResults.Length * 2];
        }

        // 重なっているオブジェクトを
        for (int i = 0; i < count; i++)
        {
            Collider hitCollider = overlapResults[i];
            overlapResults[i] = null;

            // コライダーがあるか、セッション ID が取得できるかを確認します。取得できない場合はそのオブジェクトを無視します。
            if (!TryGetSession(hitCollider, out string sessionId, out int entityId, out Vector3 position))
                continue;

            // 転送直後に移動先の同じ境界内へスポーンしたセッションが、最初の退出で即座に再転送されるのを防ぎます。
            if (SuppressedUntilOutside.Contains(sessionId))
            {
                suppressedInside.Add(sessionId);
                continue;
            }

            bool wasInside = _insideSessions.ContainsKey(sessionId);
            currentInside.Add(sessionId);
            _insideSessions[sessionId] = new BoundaryContact(entityId, position);

            // 初回進入時にプレウォームを要求します。すでにプレウォーム済みの場合は再要求しません。
            if (!wasInside && !_prewarmedSessions.Contains(sessionId))
            {
                _prewarmedSessions.Add(sessionId);
                gatewayConnecter.RequestZonePrewarm(sessionId, position, GetEntityVelocity(entityId), targetZoneName);
            }
        }

        if (allowNpcTransfer)
        {
            // SuppressedUntilOutside に登録されているセッションのうち、境界内に存在しないセッションを解除します。
            gatewayConnecter.CopyNpcEntityIdsTo(_npcEntityIdSnapshot);
            foreach (int entityId in _npcEntityIdSnapshot)
            {
                GameObject entity = NetworkEntityManager.GetEntity(entityId);
                if (entity == null || !ContainsWorldPosition(entity.transform.position))
                    continue;

                if (_suppressedNpcsUntilOutside.Contains(entityId))
                {
                    suppressedNpcEntitiesInside.Add(entityId);
                    continue;
                }

                Vector3 position = entity.transform.position;
                currentNpcEntities.Add(entityId);
                _insideNpcEntities[entityId] = new BoundaryContact(entityId, position);
            }
        }
        else
        {
            ClearNpcTransferTracking();
        }

        if (SuppressedUntilOutside.Count > 0)
        {
            List<string> clearSuppression = _clearSuppressionBuffer;
            clearSuppression.Clear();
            foreach (string sessionId in SuppressedUntilOutside)
            {
                if (!suppressedInside.Contains(sessionId))
                    clearSuppression.Add(sessionId);
            }

            foreach (string sessionId in clearSuppression)
            {
                SuppressedUntilOutside.Remove(sessionId);
                Debug.Log($"[ZoneBoundaryTrigger] Transfer suppression cleared after leaving boundary: sessionId={sessionId}");
            }
        }

        if (allowNpcTransfer && _suppressedNpcsUntilOutside.Count > 0)
        {
            List<int> clearNpcSuppression = _clearNpcSuppressionBuffer;
            clearNpcSuppression.Clear();
            foreach (int entityId in _suppressedNpcsUntilOutside)
            {
                if (!suppressedNpcEntitiesInside.Contains(entityId))
                    clearNpcSuppression.Add(entityId);
            }

            foreach (int entityId in clearNpcSuppression)
            {
                _suppressedNpcsUntilOutside.Remove(entityId);
                Debug.Log($"[ZoneBoundaryTrigger] NPC transfer suppression cleared after leaving boundary: entityId={entityId}");
            }
        }

        return currentInside;
    }

    /// <summary>
    /// NPC 転送を無効化した境界に残っていた追跡・抑制状態を破棄します。
    /// 再有効化後に、無効化前の退出を再試行しないためです。
    /// </summary>
    private void ClearNpcTransferTracking()
    {
        _insideNpcEntities.Clear();
        _suppressedNpcsUntilOutside.Clear();
        _currentNpcEntitiesBuffer.Clear();
        _suppressedNpcEntitiesInsideBuffer.Clear();
        _exitedNpcEntitiesBuffer.Clear();
        _clearNpcSuppressionBuffer.Clear();
        _npcEntityIdSnapshot.Clear();
    }

    private bool ContainsWorldPosition(Vector3 worldPosition)
    {
        if (triggerBoxCollider == null)
            triggerBoxCollider = GetComponent<BoxCollider>();
        if (triggerBoxCollider == null)
            return false;

        Vector3 absScale = new(
            Mathf.Abs(transform.lossyScale.x),
            Mathf.Abs(transform.lossyScale.y),
            Mathf.Abs(transform.lossyScale.z));
        // 縮退軸では逆変換や許容幅の除算が非有限値になるため、境界自体を無効として扱います。
        if (absScale.x <= MinimumBoundaryScale ||
            absScale.y <= MinimumBoundaryScale ||
            absScale.z <= MinimumBoundaryScale)
        {
            return false;
        }

        Vector3 offset = transform.InverseTransformPoint(worldPosition) - triggerBoxCollider.center;
        // 接地位置や浮動小数のわずかなずれで、境界面上を通過する NPC を取りこぼさないためです。
        var localTolerance = new Vector3(
            BoundaryPositionToleranceMeters / absScale.x,
            BoundaryPositionToleranceMeters / absScale.y,
            BoundaryPositionToleranceMeters / absScale.z);
        Vector3 halfSize = triggerBoxCollider.size * 0.5f + localTolerance;
        return Mathf.Abs(offset.x) <= halfSize.x &&
               Mathf.Abs(offset.y) <= halfSize.y &&
               Mathf.Abs(offset.z) <= halfSize.z;
    }

    /// <summary>
    /// 衝突した GameObject から登録 ID と担当セッションを逆引きし、転送判定に必要な現在位置をまとめて取得します。
    /// </summary>
    /// <param name="other">other。</param>
    /// <param name="sessionId">対象セッションの ID。</param>
    /// <param name="entityId">対象を識別する ID。</param>
    /// <param name="position">使用する位置。</param>
    /// <returns>処理に成功した場合は <c>true</c>、それ以外は <c>false</c>。</returns>
    private bool TryGetSession(Collider other, out string sessionId, out int entityId, out Vector3 position)
    {
        sessionId = string.Empty;
        entityId = -1;
        position = default;

        if (gatewayConnecter == null || other == null) return false;

        entityId = GetRegisteredEntityId(other);
        if (entityId < 0) return false;
        if (!gatewayConnecter.TryGetSessionId(entityId, out sessionId)) return false;

        position = other.transform.position;
        return true;
    }

    /// <summary>
    /// 子オブジェクトの Collider も追跡できるよう、親階層から登録済みエンティティを検索します。
    /// </summary>
    /// <param name="other">走査で見つかった Collider。</param>
    /// <returns>登録済みエンティティの ID。見つからない場合は -1。</returns>
    private static int GetRegisteredEntityId(Collider other)
    {
        Transform current = other != null ? other.transform : null;
        while (current != null)
        {
            int entityId = NetworkEntityManager.GetEntityId(current.gameObject);
            if (entityId >= 0)
                return entityId;

            current = current.parent;
        }

        return -1;
    }

    /// <summary>
    /// クールダウンと退出方向を検証し、戻り側への退出ならプレウォームを破棄、移動先側なら本転送を要求します。
    /// </summary>
    /// <param name="sessionId">対象セッションの ID。</param>
    /// <param name="entityId">対象を識別する ID。</param>
    /// <param name="insidePosition">inside位置。</param>
    /// <param name="exitPosition">exit位置。</param>
    private void TryRequestTransfer(string sessionId, int entityId, Vector3 insidePosition, Vector3 exitPosition)
    {
        GameObject entity = NetworkEntityManager.GetEntity(entityId);
        if (entity != null && entity.TryGetComponent(out EntityHealth health) && health.IsDead)
        {
            _prewarmedSessions.Remove(sessionId);
            gatewayConnecter.CancelZonePrewarm(sessionId);
            Debug.Log($"[ZoneBoundaryTrigger] Rejected transfer while respawn is pending: sessionId={sessionId}, entityId={entityId}");
            return;
        }

        Vector3 exitDelta = exitPosition - insidePosition;

        // 最後の FixedUpdate からの移動量ではなく、転送 face のどちら側へ出たかで判定する。
        // 低速移動では exitDelta が極小になり、正しい方向へ抜けても転送が永久に
        // 却下され、そのまま現在 Zone の床端から落下してしまうため。
        Vector3 transferExitPlane = GetTransferExitPlane();
        if (!IsExitTowardTransfer(transferExitPlane, exitPosition, transferExitDirection, minExitDistance, transform.right))
        {
            _prewarmedSessions.Remove(sessionId);
            gatewayConnecter.CancelZonePrewarm(sessionId);
            Debug.Log($"[ZoneBoundaryTrigger] Ignored exit on source side: sessionId={sessionId}, delta={exitDelta}, required={transferExitDirection}");
            return;
        }

        _prewarmedSessions.Remove(sessionId);
        Vector3 handoffPosition = exitPosition;
        Debug.Log($"[ZoneBoundaryTrigger] Zone transfer triggered on directional exit: sessionId={sessionId}, targetZoneName={targetZoneName}, pos={handoffPosition}, delta={exitDelta}");
        gatewayConnecter.RequestZoneTransfer(sessionId, handoffPosition, GetEntityVelocity(entityId), targetZoneName);
    }

    /// <summary>
    /// NPC の退出方向を検証し、Gateway への送信成功後に転送元から完全に退場させます。
    /// </summary>
    /// <param name="entityId">転送する NPC の ID。</param>
    /// <param name="insidePosition">境界内で最後に確認した位置。</param>
    /// <param name="exitPosition">境界退出後の位置。</param>
    /// <returns>退出判定が完了した場合は <c>true</c>。送信できず再試行する場合は <c>false</c>。</returns>
    private bool TryRequestNpcTransfer(int entityId, Vector3 insidePosition, Vector3 exitPosition)
    {
        Vector3 transferExitPlane = GetTransferExitPlane();
        if (!IsExitTowardTransfer(transferExitPlane, exitPosition, transferExitDirection, minExitDistance, transform.right))
        {
            Debug.Log($"[ZoneBoundaryTrigger] Ignored NPC exit on source side: entityId={entityId}, delta={exitPosition - insidePosition}, required={transferExitDirection}");
            return true;
        }

        GameObject entity = NetworkEntityManager.GetEntity(entityId);
        if (entity == null)
            return true;

        Vector3 velocity = GetEntityVelocity(entityId);
        bool isProjectile = entity.TryGetComponent(out ProjectileMovement projectile);
        float remainingLifetimeSec = isProjectile ? projectile.RemainingLifetimeSec : -1f;
        int currentHealth = entity.TryGetComponent(out EntityHealth health) ? health.CurrentHealth : -1;
        int projectileDamage = isProjectile ? projectile.Damage : 0;
        int projectileFaction = isProjectile ? (int)projectile.Faction : 0;

        if (!gatewayConnecter.RequestNpcTransfer(
                entityId,
                exitPosition,
                velocity,
                remainingLifetimeSec,
                targetZoneName,
                currentHealth,
                projectileDamage,
                projectileFaction))
        {
            return false;
        }

        // 撃破ではない離脱なので、生成元スポナーの枠を戻す（設計 7.6）。
        if (entity.TryGetComponent(out EnemyBase enemy))
            enemy.NotifyLeftZone();

        NpcDirector npcDirector = FindFirstObjectByType<NpcDirector>();
        npcDirector?.UnregisterManagedMovement(entityId);
        gatewayConnecter.UnregisterNpcEntity(entityId);
        // 実体は移動先ゾーンで生き続けるハンドオフ元の破棄なので、ローカル採番は回収しない（設計 §7）。
        NetworkEntityManager.RemoveEntity(entityId, recycle: false);
        Debug.Log($"[ZoneBoundaryTrigger] NPC zone transfer triggered: entityId={entityId}, targetZoneName={targetZoneName}, pos={exitPosition}, velocity={velocity}, remainingLifetimeSec={remainingLifetimeSec:F3}");
        return true;
    }

    /// <summary>
    /// 境界の転送 face に対して、退出位置が指定方向の転送側にあるかを判定します。
    /// Player と NPC の経路で同じ規則を使い、scene 検査でも方向契約を直接検証できます。
    /// </summary>
    public static bool IsExitTowardTransfer(
        Vector3 transferExitPlane,
        Vector3 exitPosition,
        Vector3 configuredDirection,
        float minimumExitDistance,
        Vector3 fallbackDirection)
    {
        Vector3 requiredDirection = GetTransferExitDirection(configuredDirection, fallbackDirection);
        return Vector3.Dot(exitPosition - transferExitPlane, requiredDirection) >= minimumExitDistance;
    }

    private Vector3 GetTransferExitPlane()
    {
        Vector3 direction = GetTransferExitDirection(transferExitDirection, transform.right);
        Vector3 localHalfSize = triggerBoxCollider.size * 0.5f;
        float projectedHalfExtent =
            Mathf.Abs(Vector3.Dot(direction, transform.TransformVector(Vector3.right * localHalfSize.x))) +
            Mathf.Abs(Vector3.Dot(direction, transform.TransformVector(Vector3.up * localHalfSize.y))) +
            Mathf.Abs(Vector3.Dot(direction, transform.TransformVector(Vector3.forward * localHalfSize.z)));
        return transform.TransformPoint(triggerBoxCollider.center) + direction * projectedHalfExtent;
    }

    private static Vector3 GetTransferExitDirection(Vector3 configuredDirection, Vector3 fallbackDirection)
        => configuredDirection.sqrMagnitude > 0.0001f
            ? configuredDirection.normalized
            : fallbackDirection.normalized;

    /// <summary>
    /// 転送後も移動を連続させるため PlayerMovement の現在速度を取得し、未登録時は静止値へフォールバックします。
    /// </summary>
    /// <param name="entityId">対象を識別する ID。</param>
    /// <returns>取得したエンティティVelocity。</returns>
    private Vector3 GetEntityVelocity(int entityId)
    {
        GameObject entity = NetworkEntityManager.GetEntity(entityId);
        if (entity == null)
            return Vector3.zero;
        if (entity.TryGetComponent(out PlayerMovement movement))
            return movement.Velocity;
        return entity.TryGetComponent(out INpcVelocitySource velocitySource)
            ? velocitySource.Velocity
            : Vector3.zero;
    }
}
