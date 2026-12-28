using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>既存の移動 packet 購読を増やさず、表示済み entity の足元と local level を演出へ接続する。</summary>
public sealed class GameplayParticleEntityEmitter : MonoBehaviour
{
    private const float DiscoverySeconds = 0.5f;
    private const float FootstepSeconds = 0.16f;
    private const float MinimumMoveDistance = 1.2f;
    private const float TeleportDistance = 2.5f;

    private sealed class EntityTrack
    {
        public PlayerMovement Movement;
        public Vector3 LastPosition;
        public float DistanceSinceFootstep;
        public float NextFootstepAt;
        public float NextGroundCheckAt;
        public bool Grounded;
        public bool HasGroundSample;
        public float LastY;
        public float AirPeakY;
        public float LastMotionAt;
    }

    private readonly struct PendingAttack
    {
        public PendingAttack(Transform transform, Vector3 direction, float at)
        {
            Transform = transform;
            Direction = direction;
            At = at;
        }
        public Transform Transform { get; }
        public Vector3 Direction { get; }
        public float At { get; }
    }

    private static readonly List<PendingAttack> PendingAttacks = new();
    private static readonly RaycastHit[] GroundHits = new RaycastHit[8];
    private readonly Dictionary<PlayerMovement, EntityTrack> _tracks = new();
    private readonly List<PlayerMovement> _stale = new();
    private float _nextDiscoveryAt;
    private ClientStatusSystem _status;
    private Client _client;
    private float _nextClientResolveAt;
    private int _localEntityId = int.MinValue;
    private int _lastEstablishedLevel;
    private bool _hasEstablishedLevel;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
#if UNITY_SERVER && !UNITY_EDITOR
        return;
#else
        if (Application.isBatchMode || FindFirstObjectByType<GameplayParticleEntityEmitter>() != null)
            return;
        DontDestroyOnLoad(new GameObject(nameof(GameplayParticleEntityEmitter)).AddComponent<GameplayParticleEntityEmitter>().gameObject);
#endif
    }

    /// <summary>受理済み Attack の slash を共有 impact timing へ遅延させる。</summary>
    internal static void ScheduleAttack(Transform entity, Vector3 direction)
    {
        if (entity == null)
            return;
        CancelPendingAttack(entity);
        PendingAttacks.Add(new PendingAttack(entity, direction, Time.unscaledTime + CombatAnimationTiming.AttackImpactSeconds));
    }

    internal static void CancelPendingAttack(Transform entity)
    {
        if (entity == null)
            return;
        PendingAttacks.RemoveAll(pending => pending.Transform == null || pending.Transform == entity);
    }

    private void OnDestroy()
    {
        if (_status != null)
            _status.StatusChanged -= OnStatusChanged;
        SceneManager.activeSceneChanged -= OnActiveSceneChanged;
        PendingAttacks.Clear();
    }

    private void OnEnable() => SceneManager.activeSceneChanged += OnActiveSceneChanged;

    private void OnDisable()
    {
        SceneManager.activeSceneChanged -= OnActiveSceneChanged;
        PendingAttacks.Clear();
        _tracks.Clear();
    }

    private static void OnActiveSceneChanged(Scene previous, Scene next) => PendingAttacks.Clear();

    private void Update()
    {
        if (!TryGetGameplayClient(out Client client))
            return;
        if (client.LocalEntityId != _localEntityId)
        {
            // WHY: transfer/relogin 直後の status は新しい identity の初期 snapshot なので level-up ではない。
            _localEntityId = client.LocalEntityId;
            _hasEstablishedLevel = false;
        }
        if (Time.unscaledTime >= _nextDiscoveryAt)
        {
            DiscoverEntities();
            ResolveStatus();
        }
        EmitScheduledAttacks();
        EmitFootsteps();
    }

    private static void EmitScheduledAttacks()
    {
        for (int index = PendingAttacks.Count - 1; index >= 0; index--)
        {
            PendingAttack pending = PendingAttacks[index];
            if (pending.Transform == null || !pending.Transform.gameObject.activeInHierarchy)
            {
                PendingAttacks.RemoveAt(index);
                continue;
            }
            if (Time.unscaledTime < pending.At)
                continue;
            PendingAttacks.RemoveAt(index);
            if (IsDead(pending.Transform.gameObject))
                continue;
            Vector3 direction = Vector3.ProjectOnPlane(pending.Direction, Vector3.up);
            if (direction.sqrMagnitude < 0.0001f)
                direction = pending.Transform.forward;
            direction.Normalize();
            GameplayParticleRuntime.Emit(GameplayParticleKind.Slash,
                pending.Transform.position + Vector3.up * 1.05f + direction * 0.65f, direction);
        }
    }

    private void ResolveStatus()
    {
        ClientStatusSystem status = FindFirstObjectByType<ClientStatusSystem>();
        if (status == _status)
            return;
        if (_status != null)
            _status.StatusChanged -= OnStatusChanged;
        _status = status;
        _hasEstablishedLevel = false;
        if (_status != null)
            _status.StatusChanged += OnStatusChanged;
    }

    private void OnStatusChanged()
    {
        if (_status == null)
            return;
        if (!_hasEstablishedLevel)
        {
            // WHY: login/full snapshot は level change ではないため、最初の確定状態は基準値にだけする。
            _lastEstablishedLevel = _status.Level;
            _hasEstablishedLevel = true;
            return;
        }
        if (_status.Level <= _lastEstablishedLevel)
        {
            _lastEstablishedLevel = _status.Level;
            return;
        }
        _lastEstablishedLevel = _status.Level;
        Client client = _client;
        GameObject local = client != null && client.HasLocalEntity ? NetworkEntityManager.GetEntity(client.LocalEntityId) : null;
        if (local != null)
            GameplayParticleRuntime.Emit(GameplayParticleKind.LevelUp, local.transform.position + Vector3.up * 1.1f, Vector3.up);
    }

    private void DiscoverEntities()
    {
        _nextDiscoveryAt = Time.unscaledTime + DiscoverySeconds;
        foreach (PlayerMovement movement in FindObjectsByType<PlayerMovement>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
        {
            if (movement != null && !_tracks.ContainsKey(movement))
                _tracks.Add(movement, new EntityTrack { Movement = movement, LastPosition = movement.transform.position, LastY = movement.transform.position.y });
        }
    }

    private void EmitFootsteps()
    {
        _stale.Clear();
        Camera camera = Camera.main;
        foreach (KeyValuePair<PlayerMovement, EntityTrack> pair in _tracks)
        {
            PlayerMovement movement = pair.Key;
            EntityTrack track = pair.Value;
            if (movement == null || !movement.gameObject.activeInHierarchy)
            {
                _stale.Add(movement);
                continue;
            }
            Vector3 current = movement.transform.position;
            Vector3 delta = current - track.LastPosition;
            float distance = delta.magnitude;
            track.LastPosition = current;
            if (distance > TeleportDistance || IsDead(movement.gameObject) || camera == null ||
                (current - camera.transform.position).sqrMagnitude > 45f * 45f)
            {
                track.DistanceSinceFootstep = 0f;
                track.HasGroundSample = false;
                continue;
            }
            float planarDistance = Vector3.ProjectOnPlane(delta, Vector3.up).magnitude;
            if (planarDistance > .0001f)
                track.LastMotionAt = Time.unscaledTime;
            else if (Time.unscaledTime - track.LastMotionAt > .15f)
                track.DistanceSinceFootstep = 0f;
            track.DistanceSinceFootstep += planarDistance;
            if (Time.unscaledTime < track.NextGroundCheckAt)
                continue;
            track.NextGroundCheckAt = Time.unscaledTime + .08f;
            bool grounded = TryResolveGround(movement.transform, out Vector3 position, out Vector3 normal, out bool water);
            bool local = _client != null && _client.HasLocalEntity && NetworkEntityManager.GetEntity(_client.LocalEntityId) == movement.gameObject;
            if (local && !movement.IsGrounded)
                grounded = false;
            if (!grounded)
            {
                track.DistanceSinceFootstep = 0f;
                track.AirPeakY = track.Grounded || !track.HasGroundSample ? current.y : Mathf.Max(current.y, track.AirPeakY);
            }
            if (track.HasGroundSample && !track.Grounded && grounded && track.AirPeakY - current.y > .35f)
                GameplayParticleRuntime.Emit(water ? GameplayParticleKind.FootSplash : GameplayParticleKind.Landing, position, normal);
            track.Grounded = grounded;
            track.HasGroundSample = true;
            track.LastY = current.y;
            if (grounded)
                track.AirPeakY = current.y;
            if (!grounded || track.DistanceSinceFootstep < MinimumMoveDistance || Time.unscaledTime < track.NextFootstepAt || IsDead(movement.gameObject))
                continue;
            track.NextFootstepAt = Time.unscaledTime + FootstepSeconds;
            track.DistanceSinceFootstep = Mathf.Min(track.DistanceSinceFootstep - MinimumMoveDistance, MinimumMoveDistance * .5f);
            GameplayParticleRuntime.Emit(water ? GameplayParticleKind.FootSplash : GameplayParticleKind.FootDust, position, normal);
        }
        foreach (PlayerMovement movement in _stale)
            _tracks.Remove(movement);
    }

    internal static bool TryResolveGround(Transform entity, out Vector3 position, out Vector3 normal, out bool water)
    {
        position = default;
        normal = Vector3.up;
        water = false;
        if (entity == null)
            return false;
        Collider capsule = entity.GetComponent<Collider>();
        float feetY = capsule != null ? capsule.bounds.min.y : entity.position.y;
        Vector3 origin = new(entity.position.x, feetY + .28f, entity.position.z);
        int hitCount = Physics.RaycastNonAlloc(origin, Vector3.down, GroundHits, .65f,
            Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
        float nearestDistance = float.PositiveInfinity;
        RaycastHit nearest = default;
        bool found = false;
        for (int index = 0; index < hitCount; index++)
        {
            RaycastHit hit = GroundHits[index];
            if (hit.collider == null || hit.collider.transform == entity || hit.collider.transform.IsChildOf(entity))
                continue;
            if (hit.distance < nearestDistance)
            {
                nearestDistance = hit.distance;
                nearest = hit;
                found = true;
            }
        }
        if (!found)
            return false;
        position = nearest.point;
        normal = nearest.normal.sqrMagnitude > 0.0001f ? nearest.normal.normalized : Vector3.up;
        water = nearest.collider.gameObject.layer == LayerMask.NameToLayer("Water");
        return true;
    }

    private static bool IsDead(GameObject entity)
    {
        EntityHealth health = entity.GetComponent<EntityHealth>();
        return health != null && health.IsDead;
    }

    private bool TryGetGameplayClient(out Client client)
    {
        if ((_client == null || !_client.isActiveAndEnabled) && Time.unscaledTime >= _nextClientResolveAt)
        {
            _client = FindFirstObjectByType<Client>();
            _nextClientResolveAt = Time.unscaledTime + .5f;
        }
        client = _client;
        return client != null && client.isActiveAndEnabled && !client.TradeProofEnabled;
    }
}
