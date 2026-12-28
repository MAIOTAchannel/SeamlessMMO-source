#if UNITY_EDITOR || DEVELOPMENT_BUILD
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using LiteNetLib;
using LiteNetLib.Utils;
using NetworkPackets.Combat;
using NetworkPackets.Movement;
using Seamless.Gameplay;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>Runs a two-client Stage 4 route through ordinary movement and public gameplay actions.</summary>
public sealed class StarterTownStage4ScenarioRunner : MonoBehaviour, INetworkPacketHandler
{
    [Serializable] public sealed class Point
    {
        public float x, y, z;
        public int zone;
        public string checkpoint, action, pointId, operationId, targetEntityKind, houseId;
        public RetreatPoint[] retreatPoints;
    }
    [Serializable] public sealed class RetreatPoint
    {
        public float x, y, z;
        public int zone;
    }
    [Serializable] public sealed class Route { public Point[] points; }
    [Serializable] public sealed class Roles { public Route A, B; }
    [Serializable] public sealed class Routes { public int schemaVersion; public Roles roles; }
    [Serializable] public sealed class Sample
    {
        public string checkpoint, action, stateDigest;
        public int zone, entity, health, peerEntity = -1;
        public bool peerRenderable;
        public float peerX, peerY, peerZ;
        public float x, y, z, authorityX, authorityY, authorityZ, elapsed;
    }
    [Serializable] public sealed class StateSnapshot
    {
        public long gold, experience;
        public int level;
        public string guildId;
        public string[] slots, quests, equipment, compendium;
    }
    [Serializable] public sealed class EnemyDeath
    {
        public int zone, entity, killer;
        public string kind;
        public float elapsed;
    }
    [Serializable] public sealed class SkillUseEvidence
    {
        public string skillId;
        public int healthBefore, healthAfter;
        public float requestedAt, acceptedAt, healthObservedAt, guardObservedAt, priorStateReceivedAt;
        public bool accepted, healthRiseObserved, guardObserved;
    }
    [Serializable] public sealed class Result
    {
        public bool Passed;
        public string Failure, Mode, Role, SessionId, stateDigest;
        public int completedPoints, activePoint;
        public Sample lastObservation;
        public Point target;
        public StateSnapshot stateSnapshot;
        public List<Sample> checkpoints = new();
        public List<string> sharedObservations = new();
        public List<string> actions = new();
        public List<string> captures = new();
        public List<EnemyDeath> deaths = new();
        public List<SkillUseEvidence> skillUses = new();
    }
    [Serializable] private sealed class RuntimeDiagnostic
    {
        public string role, mode, sessionState, action, checkpoint, failure;
        public int pointIndex, currentZone, localEntity, targetZone, probeZone, probeHealth, peerEntity = -1;
        public bool hasLocalEntity, hasLocalObject, awaitingAck, actionStarted, capturePending, peerRenderable;
        public float elapsed, pointElapsed, probeAge, x, y, z, targetX, targetY, targetZ;
        public float authorityX, authorityY, authorityZ, peerX, peerY, peerZ, peerDistance;
        public float moveInputX, moveInputY, localVelocityX, localVelocityY, localVelocityZ;
        public bool localGrounded, localSimulationPaused, localActiveSelf, localActiveInHierarchy, localMovementEnabled;
        public bool rendezvousPending, ownReadyWritten, peerReadyObserved;
        public int rendezvousOrdinal;
        public float rendezvousElapsed;
    }

    [Serializable] private sealed class ReadyMarker
    {
        public string role, mode, sessionId, checkpoint;
        public int ordinal, pointIndex, zone, entity;
        public float x, y, z, authorityX, authorityY, authorityZ;
    }

    private Client _client;
    private WorldInteractionPresenter _interactions;
    private ClientInventorySystem _inventory;
    private ClientCombatSystem _combat;
    private ClientSkillSystem _skills;
    private Route _route;
    private readonly Result _result = new();
    private readonly HashSet<string> _enteredHouses = new(StringComparer.Ordinal);
    private readonly HashSet<string> _exitedHouses = new(StringComparer.Ordinal);
    private DevelopmentScenarioProbePacket _probe;
    private string _resultPath, _peerResultPath, _expectedStatePath;
    private int _index, _observedZone;
    private float _started, _pointStarted, _arrived = -1, _lastProbeSent, _probeReceived, _actionAt, _ackStarted;
    private StateSnapshot _actionBeforeState;
    private int _attackTargetEntityId = -1;
    private bool _attackTargetDied;
    private bool _enemyEvidenceRecorded;
    private int _retreatIndex = -1;
    private float _retreatSettledAt = -1f;
    private bool _done, _awaitingAck, _actionStarted, _actionComplete;
    private bool _capturePending, _finishAfterCapture;
    private string _capturePath;
    private Sample _captureSample;
    private float _captureStarted;
    private float _lastRuntimeDiagnostic = float.NegativeInfinity;
    private bool _rendezvousPending, _ownReadyWritten, _peerReadyObserved;
    private Point _rendezvousPoint;
    private ReadyMarker _ownReady;
    private float _rendezvousStarted, _readyStableStarted;
    private Vector3 _readyStablePosition;
    private SkillUseEvidence _pendingSkillUse;
    private float _nextHealRequestAt, _nextGuardRequestAt, _nextSkillRequestAt;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        if (!Argument("-starterTownStage4Result", out _) || !Argument("-starterTownStage4Routes", out _)) return;
        SceneManager.sceneLoaded -= OnSceneLoaded;
        SceneManager.sceneLoaded += OnSceneLoaded;
        TryAttach();
    }

    private static void OnSceneLoaded(Scene scene, LoadSceneMode mode) => TryAttach();

    private static void TryAttach()
    {
        Client client = FindFirstObjectByType<Client>();
        if (client == null || client.GetComponent<StarterTownStage4ScenarioRunner>() != null) return;
        client.gameObject.AddComponent<StarterTownStage4ScenarioRunner>();
        SceneManager.sceneLoaded -= OnSceneLoaded;
    }

    private void Awake()
    {
        Application.runInBackground = true;
        _client = GetComponent<Client>();
        _client.AddPacketHandler(this);
        Argument("-starterTownStage4Result", out _resultPath);
        Argument("-starterTownStage4PeerResult", out _peerResultPath);
        Argument("-starterTownStage4Routes", out string routePath);
        Argument("-starterTownStage4Role", out string role);
        Argument("-starterTownStage4Mode", out string mode);
        Argument("-starterTownStage4ExpectedState", out _expectedStatePath);
        _result.Role = role ?? string.Empty;
        _result.Mode = mode ?? "gameplay";
        _started = _pointStarted = Time.unscaledTime;
        try
        {
            Routes routes = JsonUtility.FromJson<Routes>(File.ReadAllText(routePath));
            if (routes == null || routes.schemaVersion != 1 || routes.roles == null ||
                (role != "A" && role != "B")) throw new InvalidDataException("Invalid Stage 4 role or route schema");
            _route = role == "A" ? routes.roles.A : routes.roles.B;
            if (_route?.points == null || _route.points.Length == 0)
                throw new InvalidDataException("Empty Stage 4 route");
            foreach (Point point in _route.points)
            {
                if (point == null) throw new InvalidDataException("Null Stage 4 route point");
                if (point.action != "EnemyAttack") continue;
                if (point.retreatPoints == null || point.retreatPoints.Length == 0)
                    throw new InvalidDataException("Missing enemy retreat path");
                foreach (RetreatPoint retreat in point.retreatPoints)
                    if (retreat == null || retreat.zone != point.zone ||
                        float.IsNaN(retreat.x) || float.IsNaN(retreat.y) || float.IsNaN(retreat.z) ||
                        float.IsInfinity(retreat.x) || float.IsInfinity(retreat.y) || float.IsInfinity(retreat.z))
                        throw new InvalidDataException("Invalid enemy retreat path");
            }
            if (string.IsNullOrWhiteSpace(_peerResultPath) ||
                string.Equals(Path.GetFullPath(_peerResultPath), Path.GetFullPath(_resultPath),
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Missing distinct peer result path");
        }
        catch (Exception exception) { Finish("route-load:" + exception.GetType().Name); }
    }

    private void OnDestroy()
    {
        if (_interactions != null) _interactions.DevelopmentServiceEntryCompleted -= OnServiceEntryCompleted;
        if (_inventory != null) _inventory.GatherCompleted -= OnGatherCompleted;
        if (_combat != null) _combat.DevelopmentEntityDiedObserved -= OnEntityDiedObserved;
    }

    public void RegisterPacketHandlers(NetPacketProcessor processor)
    {
        processor.SubscribeReusable<DevelopmentScenarioProbePacket>(packet =>
        {
            if (packet.EntityId != _client.LocalEntityId) return;
            _probe = new DevelopmentScenarioProbePacket
            {
                EntityId = packet.EntityId, ZoneId = packet.ZoneId,
                PositionX = packet.PositionX, PositionY = packet.PositionY, PositionZ = packet.PositionZ,
                CurrentHealth = packet.CurrentHealth, IsPendingRespawn = packet.IsPendingRespawn,
                MaxHealth = packet.MaxHealth, HasGuard = packet.HasGuard,
            };
            _probeReceived = Time.unscaledTime;
        });
    }

    private void Update()
    {
        if (_done) return;
        float now = Time.unscaledTime;
        if (now - _lastRuntimeDiagnostic >= 1f)
        {
            _lastRuntimeDiagnostic = now;
            WriteRuntimeDiagnostic(now);
        }
        if (_capturePending)
        {
            if (File.Exists(_capturePath) && new FileInfo(_capturePath).Length > 64)
                CompleteCheckpointCapture();
            if (_capturePending && now - _captureStarted > 20f)
                Finish("checkpoint-capture-timeout:" + _captureSample?.checkpoint);
            return;
        }
        if (_rendezvousPending &&
            (_client.CurrentSessionState != Client.SessionState.Connected || !_client.HasLocalEntity))
        {
            if (!ClearOwnReadyMarker()) return;
            Finish("binding-lost-during-rendezvous");
            return;
        }
        if (_client.CurrentSessionState != Client.SessionState.Connected || !_client.HasLocalEntity)
        {
            if (now - _pointStarted > 100f) Finish("client-not-ready");
            return;
        }
        GameObject player = NetworkEntityManager.GetEntity(_client.LocalEntityId);
        if (player == null)
        {
            if (_rendezvousPending && now - _rendezvousStarted > 300f && ClearOwnReadyMarker())
                Finish("checkpoint-rendezvous-player-missing:" + _rendezvousPoint.checkpoint);
            return;
        }
        BindRuntimeSystems();
        if (now - _lastProbeSent > .2f && _client.NetManager.FirstPeer != null)
        {
            _client.SendControlPacket(_client.NetManager.FirstPeer,
                new DevelopmentScenarioCommandRequestPacket { EntityId = _client.LocalEntityId, Command = 2 });
            _lastProbeSent = now;
        }
        DriveCombatSupport(now);
        if (_rendezvousPending)
        {
            UpdateRendezvous(now, player);
            return;
        }
        if (_awaitingAck)
        {
            if (now - _ackStarted > 300f) { Finish("checkpoint-ack-timeout:" + _index); return; }
            _client.SetDevelopmentAutomationMoveInput(Vector2.zero);
            if (_client.CurrentZoneId != _observedZone) { Finish("binding-changed-during-checkpoint"); return; }
            string ack = _resultPath + ".ack";
            if (File.Exists(ack) && int.TryParse(File.ReadAllText(ack), out int count) && count == _result.checkpoints.Count)
            {
                _awaitingAck = false;
                if (_finishAfterCapture) Finish(null);
                else Next(now);
            }
            return;
        }
        if (_result.Mode == "relogin") { VerifyRelogin(now, player); return; }
        if (now - _pointStarted > 100f) { Finish("point-timeout:" + _index); return; }

        Point point = _route.points[_index];
        int zone = _client.CurrentZoneId;
        if (zone != _observedZone)
        {
            if (zone != point.zone) { Finish("unexpected-binding:" + zone + ":point:" + _index); return; }
            _observedZone = zone;
        }
        Vector3 position = player.transform.position;
        _result.activePoint = _index;
        _result.target = point;
        _result.lastObservation = SampleAt(point, position, now);
        if (position.y < -10 || (_probe != null && (_probe.CurrentHealth <= 0 || _probe.IsPendingRespawn)))
        { Finish("fall-or-death"); return; }
        Vector2 delta = new(point.x - position.x, point.z - position.z);
        bool chasingEnemy = _actionStarted && string.Equals(point.action, "EnemyAttack", StringComparison.Ordinal);
        if ((!chasingEnemy && delta.magnitude > .45f) || zone != point.zone)
        {
            _arrived = -1;
            _client.SetDevelopmentAutomationMoveInput(Vector2.ClampMagnitude(delta * 2f, 1f));
            return;
        }
        _client.SetDevelopmentAutomationMoveInput(Vector2.zero);
        if (string.IsNullOrEmpty(point.checkpoint) &&
            (string.IsNullOrEmpty(point.action) || point.action == "Move"))
        { Next(now); return; }
        if (_arrived < 0) _arrived = now;
        if ((!chasingEnemy && now - _arrived < 2f) || _probe == null ||
            (!chasingEnemy && _probeReceived < _arrived + 1f) ||
            (chasingEnemy && _probeReceived < now - 1f) ||
            _probe.EntityId != _client.LocalEntityId || _probe.ZoneId != zone)
            return;
        Vector3 authority = new(_probe.PositionX, _probe.PositionY, _probe.PositionZ);
        if (!chasingEnemy && Vector3.Distance(authority, position) > 1.5f)
        { Finish("authority-position-mismatch:" + _index); return; }
        if (!AdvanceAction(point, position, now)) return;
        if (string.IsNullOrEmpty(point.checkpoint)) { Next(now); return; }
        BeginRendezvous(point, position, now);
    }

    private void BeginRendezvous(Point point, Vector3 position, float now)
    {
        _client.SetDevelopmentAutomationMoveInput(Vector2.zero);
        _rendezvousPoint = point;
        _rendezvousStarted = _readyStableStarted = now;
        _readyStablePosition = position;
        _peerReadyObserved = false;
        _ownReadyWritten = false;
        _ownReady = new ReadyMarker
        {
            role = _result.Role, mode = _result.Mode, sessionId = _client.SessionId,
            checkpoint = point.checkpoint, ordinal = _result.checkpoints.Count + 1,
            pointIndex = _index, zone = _client.CurrentZoneId, entity = _client.LocalEntityId,
        };
        if (string.IsNullOrWhiteSpace(_ownReady.sessionId) || _ownReady.entity < 0 ||
            _ownReady.zone != point.zone)
        { Finish("invalid-rendezvous-identity:" + point.checkpoint); return; }
        try { File.Delete(_resultPath + ".ready.json"); }
        catch (Exception exception) { Finish("ready-marker-reset:" + exception.GetType().Name); return; }
        _rendezvousPending = true;
    }

    private void UpdateRendezvous(float now, GameObject player)
    {
        _client.SetDevelopmentAutomationMoveInput(Vector2.zero);
        if (now - _rendezvousStarted > 300f)
        { if (ClearOwnReadyMarker()) Finish("checkpoint-rendezvous-timeout:" + _rendezvousPoint.checkpoint); return; }
        if (_client.CurrentZoneId != _ownReady.zone || _client.LocalEntityId != _ownReady.entity ||
            !string.Equals(_client.SessionId, _ownReady.sessionId, StringComparison.Ordinal))
        { if (ClearOwnReadyMarker()) Finish("binding-changed-during-rendezvous"); return; }

        Vector3 position = player.transform.position;
        if (position.y < -10f ||
            (_result.Mode != "relogin" && _rendezvousPoint.action != "EnemyAttack" &&
             new Vector2(_rendezvousPoint.x - position.x, _rendezvousPoint.z - position.z).magnitude > .45f))
        { if (ClearOwnReadyMarker()) Finish("left-checkpoint-during-rendezvous"); return; }
        if (_rendezvousPoint.action == "EnemyAttack")
        {
            RetreatPoint last = _rendezvousPoint.retreatPoints[_rendezvousPoint.retreatPoints.Length - 1];
            if (new Vector2(last.x - position.x, last.z - position.z).magnitude > .45f ||
                TryFindEnemyTarget(_rendezvousPoint.targetEntityKind, position, out _, out _))
            { if (ClearOwnReadyMarker()) Finish("unsafe-enemy-rendezvous"); return; }
        }
        if (Vector3.Distance(position, _readyStablePosition) > .25f)
        {
            _readyStablePosition = position;
            _readyStableStarted = now;
            if (!ClearOwnReadyMarker()) return;
            return;
        }
        if (_ownReadyWritten &&
            Vector3.Distance(position, new Vector3(_ownReady.x, _ownReady.y, _ownReady.z)) > .25f)
        {
            _readyStablePosition = position;
            _readyStableStarted = now;
            if (!ClearOwnReadyMarker()) return;
            return;
        }
        if (_probe == null || _probeReceived < now - 1f || _probe.ZoneId != _ownReady.zone ||
            Vector3.Distance(position, new Vector3(_probe.PositionX, _probe.PositionY, _probe.PositionZ)) > 1.5f)
        {
            if (!ClearOwnReadyMarker()) return;
            return;
        }
        if (_probe.EntityId != _ownReady.entity || _probe.CurrentHealth <= 0 || _probe.IsPendingRespawn)
        { if (ClearOwnReadyMarker()) Finish("dead-or-unbound-during-rendezvous"); return; }
        if (now - _readyStableStarted < 1f) return;
        if (!_ownReadyWritten)
        {
            _ownReady.x = position.x; _ownReady.y = position.y; _ownReady.z = position.z;
            _ownReady.authorityX = _probe.PositionX;
            _ownReady.authorityY = _probe.PositionY;
            _ownReady.authorityZ = _probe.PositionZ;
            try
            {
                string path = _resultPath + ".ready.json";
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
                string temporary = path + ".tmp";
                File.WriteAllText(temporary, JsonUtility.ToJson(_ownReady, true));
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
                _ownReadyWritten = true;
            }
            catch (Exception exception)
            { Finish("ready-marker-write:" + exception.GetType().Name); return; }
        }

        ReadyMarker peerReady;
        try
        {
            string path = _peerResultPath + ".ready.json";
            if (!File.Exists(path)) return;
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using StreamReader reader = new(stream, Encoding.UTF8);
            peerReady = JsonUtility.FromJson<ReadyMarker>(reader.ReadToEnd());
        }
        catch (Exception) { return; }
        if (peerReady == null || peerReady.role != (_result.Role == "A" ? "B" : "A") ||
            peerReady.mode != _ownReady.mode || peerReady.ordinal != _ownReady.ordinal ||
            peerReady.pointIndex < 0 ||
            !string.Equals(peerReady.checkpoint, _ownReady.checkpoint, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(peerReady.sessionId) ||
            string.Equals(peerReady.sessionId, _ownReady.sessionId, StringComparison.Ordinal) ||
            peerReady.zone != _ownReady.zone || peerReady.entity < 0 ||
            peerReady.entity == _ownReady.entity ||
            float.IsNaN(peerReady.x) || float.IsNaN(peerReady.y) || float.IsNaN(peerReady.z) ||
            float.IsInfinity(peerReady.x) || float.IsInfinity(peerReady.y) || float.IsInfinity(peerReady.z))
            return;
        _peerReadyObserved = true;
        Sample checkpoint = SampleAt(_rendezvousPoint, position, now,
            observePeer: true, expectedPeerEntityId: peerReady.entity);
        if (checkpoint.peerEntity != peerReady.entity || !checkpoint.peerRenderable ||
            Vector3.Distance(new Vector3(checkpoint.peerX, checkpoint.peerY, checkpoint.peerZ),
                new Vector3(peerReady.x, peerReady.y, peerReady.z)) > 1.5f ||
            Vector3.Distance(position, new Vector3(_ownReady.x, _ownReady.y, _ownReady.z)) > .25f)
            return;
        checkpoint.stateDigest = CaptureDigest();
        if (_result.Mode == "relogin" &&
            !string.Equals(checkpoint.stateDigest, _result.stateDigest, StringComparison.Ordinal))
        { Finish("relogin-state-changed-during-rendezvous"); return; }
        _rendezvousPending = false;
        BeginCheckpointCapture(checkpoint);
    }

    private bool ClearOwnReadyMarker()
    {
        if (!_ownReadyWritten) return true;
        try
        {
            File.Delete(_resultPath + ".ready.json");
            _ownReadyWritten = false;
            return true;
        }
        catch (Exception exception)
        {
            Finish("ready-marker-delete:" + exception.GetType().Name);
            return false;
        }
    }

    private bool AdvanceAction(Point point, Vector3 position, float now)
    {
        string action = point.action ?? string.Empty;
        if (action.Length == 0 || action == "Move" || action == "Observe")
            return true;
        if (action is "HouseEnter" or "HouseExit")
        {
            if (string.IsNullOrWhiteSpace(point.houseId)) { Finish("missing-house-id"); return false; }
            if (action == "HouseEnter") _enteredHouses.Add(point.houseId);
            else if (!_enteredHouses.Contains(point.houseId)) { Finish("house-exit-before-entry:" + point.houseId); return false; }
            else _exitedHouses.Add(point.houseId);
            _result.actions.Add(action + ":" + point.houseId);
            return true;
        }
        if (!_actionStarted)
        {
            _actionStarted = true;
            _actionAt = now;
            _actionBeforeState = CaptureState();
            if (action == "Gather" || action.StartsWith("Service", StringComparison.Ordinal))
            {
                if (_interactions == null || !_interactions.TryDevelopmentInteractPlacedPoint(point.pointId))
                { Finish("interaction-unavailable:" + point.pointId); return false; }
            }
            else if (action != "EnemyAttack" && action != "SecurityProbe")
            { Finish("unsupported-action:" + action); return false; }
        }
        if (action == "SecurityProbe" && !_actionComplete)
        {
            if (!TryFindOtherPlayer(position, out int otherEntityId))
            { if (now - _arrived > 20f) Finish("security-target-unavailable"); return false; }
            NetPeer peer = _client.NetManager?.FirstPeer;
            if (peer == null) { Finish("security-gateway-unavailable"); return false; }
            _client.SendObject(peer, new MoveInputPacket
            { EntityId = otherEntityId, InputX = 1f, InputY = 0f }, DeliveryMethod.ReliableOrdered);
            _client.SendObject(peer, new AttackRequestPacket
            { EntityId = otherEntityId, DirX = 1f }, DeliveryMethod.ReliableOrdered);
            _client.SendObject(peer, new DodgeRequestPacket
            { EntityId = otherEntityId, DirX = 1f }, DeliveryMethod.ReliableOrdered);
            _result.actions.Add("SecurityProbe:sent-three-forged-gameplay-packets:target=" + otherEntityId);
            _actionComplete = true;
        }
        if (action == "EnemyAttack")
        {
            _client.SetDevelopmentAutomationMoveInput(Vector2.zero);
            GameObject trackedEnemy = _attackTargetEntityId >= 0
                ? NetworkEntityManager.GetEntity(_attackTargetEntityId) : null;
            if (!_attackTargetDied && trackedEnemy == null && _attackTargetEntityId < 0 &&
                now - _actionAt > .5f &&
                TryFindEnemyTarget(point.targetEntityKind, position, out int targetEntityId, out _))
            {
                _attackTargetEntityId = targetEntityId;
                trackedEnemy = NetworkEntityManager.GetEntity(targetEntityId);
                _actionAt = now;
            }
            if (!_attackTargetDied && trackedEnemy != null)
            {
                Vector3 direction = trackedEnemy.transform.position - position;
                direction.y = 0f;
                if (direction.sqrMagnitude > 2.4f * 2.4f)
                    _client.SetDevelopmentAutomationMoveInput(Vector2.ClampMagnitude(
                        new Vector2(direction.x, direction.z) * 2f, 1f));
                else if (direction.sqrMagnitude > .01f && now - _actionAt > .5f)
                {
                    _client.SendAttackRequest(direction.normalized);
                    _actionAt = now;
                }
            }
            ClientStatusSystem status = GetComponent<ClientStatusSystem>();
            if (_attackTargetDied && status != null &&
                (status.Level > _actionBeforeState.level || status.Experience > _actionBeforeState.experience))
            {
                if (!_enemyEvidenceRecorded)
                {
                    _result.actions.Add("EnemyKill:" + point.targetEntityKind + ":entity=" + _attackTargetEntityId +
                        ":killer=" + _client.LocalEntityId + ":level=" + _actionBeforeState.level + "->" + status.Level +
                        ":experience=" + _actionBeforeState.experience + "->" + status.Experience);
                    _enemyEvidenceRecorded = true;
                }
                // The required kill is complete. Return along an explicitly validated
                // same-Zone path before publishing the two-client checkpoint.
                if (_retreatIndex < 0) _retreatIndex = 0;
                if (_retreatIndex < point.retreatPoints.Length)
                {
                    RetreatPoint retreat = point.retreatPoints[_retreatIndex];
                    Vector2 delta = new(retreat.x - position.x, retreat.z - position.z);
                    if (delta.magnitude > .45f)
                    {
                        _retreatSettledAt = -1f;
                        _client.SetDevelopmentAutomationMoveInput(Vector2.ClampMagnitude(delta * 2f, 1f));
                    }
                    else
                    {
                        _retreatIndex++;
                        if (_retreatIndex == point.retreatPoints.Length) _retreatSettledAt = now;
                    }
                }
                if (_retreatIndex >= point.retreatPoints.Length)
                {
                    RetreatPoint last = point.retreatPoints[point.retreatPoints.Length - 1];
                    Vector2 remaining = new(last.x - position.x, last.z - position.z);
                    if (remaining.magnitude > .45f)
                    {
                        _retreatIndex = point.retreatPoints.Length - 1;
                        _retreatSettledAt = -1f;
                        _client.SetDevelopmentAutomationMoveInput(Vector2.ClampMagnitude(remaining * 2f, 1f));
                    }
                    else if (_retreatSettledAt >= 0f && now - _retreatSettledAt >= 2f &&
                        _probeReceived >= _retreatSettledAt + 1f &&
                        _probe.ZoneId == point.zone && _probe.EntityId == _client.LocalEntityId &&
                        _probe.CurrentHealth > 0 && !_probe.IsPendingRespawn)
                    {
                        if (Vector3.Distance(position,
                            new Vector3(_probe.PositionX, _probe.PositionY, _probe.PositionZ)) > 1.5f)
                        { Finish("authority-position-mismatch:" + _index); return false; }
                        if (!TryFindEnemyTarget(point.targetEntityKind, position, out _, out _))
                        {
                            _result.actions.Add("EnemyRetreat:" + point.targetEntityKind + ":zone=" +
                                point.zone + ":x=" + position.x + ":z=" + position.z +
                                ":health=" + _probe.CurrentHealth);
                            _actionComplete = true;
                        }
                    }
                }
            }
        }
        if (_actionComplete && (action == "Gather" ||
            action.StartsWith("Service", StringComparison.Ordinal) && action != "ServiceEnter"))
        {
            if (!HasExpectedBusinessDelta(point, _actionBeforeState, CaptureState()))
            {
                if (now - _arrived > 20f) Finish("business-result-unconfirmed:" + action);
                return false;
            }
        }
        if (now - _arrived > (action == "EnemyAttack" ? 60f : 20f) && !_actionComplete)
        { Finish("action-timeout:" + action + ":" + point.pointId); return false; }
        return _actionComplete;
    }

    private static bool TryFindEnemyTarget(string kind, Vector3 playerPosition, out int entityId, out Vector3 target)
    {
        entityId = -1;
        target = default;
        if (string.IsNullOrWhiteSpace(kind)) return false;
        float closest = 20f * 20f;
        bool found = false;
        foreach (Transform candidate in FindObjectsByType<Transform>(FindObjectsSortMode.None))
        {
            if (candidate == null || candidate.name.IndexOf(kind, StringComparison.Ordinal) < 0)
                continue;
            EnemyCreaturePresentation presentation = candidate.GetComponent<EnemyCreaturePresentation>();
            if (presentation == null || presentation.IsDead || presentation.Definition == null)
                continue;
            int candidateId = NetworkEntityManager.GetEntityId(candidate.gameObject);
            if (candidateId < 0) continue;
            float distance = (candidate.position - playerPosition).sqrMagnitude;
            if (distance >= closest) continue;
            closest = distance;
            entityId = candidateId;
            target = candidate.position;
            found = true;
        }
        return found;
    }

    private bool TryFindOtherPlayer(Vector3 playerPosition, out int otherEntityId)
    {
        otherEntityId = -1;
        float closest = 100f * 100f;
        foreach (PlayerMovement candidate in FindObjectsByType<PlayerMovement>(FindObjectsSortMode.None))
        {
            if (candidate == null || !candidate.gameObject.activeInHierarchy ||
                candidate.GetComponent<EnemyCreaturePresentation>() != null) continue;
            int entityId = NetworkEntityManager.GetEntityId(candidate.gameObject);
            if (entityId < 0 || entityId == _client.LocalEntityId) continue;
            float distance = (candidate.transform.position - playerPosition).sqrMagnitude;
            if (distance >= closest) continue;
            closest = distance;
            otherEntityId = entityId;
        }
        return otherEntityId >= 0;
    }

    private static long ItemCount(StateSnapshot state, string itemId)
    {
        if (state?.slots == null || string.IsNullOrEmpty(itemId)) return 0;
        string prefix = itemId + ":";
        long total = 0;
        foreach (string slot in state.slots)
            if (slot != null && slot.StartsWith(prefix, StringComparison.Ordinal) &&
                long.TryParse(slot.Substring(prefix.Length), out long count)) total += count;
        return total;
    }

    private static bool HasQuestStatus(StateSnapshot state, string questId, ClientQuestStatus status) =>
        state?.quests != null && state.quests.Any(value => value != null &&
            value.StartsWith(questId + ":" + (int)status + ":", StringComparison.Ordinal));

    private bool HasExpectedBusinessDelta(Point point, StateSnapshot before, StateSnapshot after)
    {
        if (before == null || after == null) return false;
        switch (point.action)
        {
            case "Gather":
                return StarterTownGameplayCatalog.TryGetGather(point.pointId, out StarterTownGameplayCatalog.Point gather) &&
                    ItemCount(after, gather.MaterialId) > ItemCount(before, gather.MaterialId);
            case "ServiceQuestAccept":
                return !HasQuestStatus(before, point.operationId, ClientQuestStatus.Active) &&
                    HasQuestStatus(after, point.operationId, ClientQuestStatus.Active);
            case "ServiceQuestClaim":
                return !HasQuestStatus(before, point.operationId, ClientQuestStatus.Claimed) &&
                    HasQuestStatus(after, point.operationId, ClientQuestStatus.Claimed);
            case "ServiceShopBuy":
                return after.gold < before.gold &&
                    ItemCount(after, point.operationId) > ItemCount(before, point.operationId);
            case "ServiceCraft":
                ClientRecipeView recipe = _inventory?.GetRecipes().FirstOrDefault(candidate =>
                    string.Equals(candidate.RecipeId, point.operationId, StringComparison.Ordinal));
                return recipe != null && recipe.Ingredients.Any(ingredient =>
                    ItemCount(after, ingredient.ItemId) < ItemCount(before, ingredient.ItemId)) &&
                    ItemCount(after, recipe.ResultItemId) > ItemCount(before, recipe.ResultItemId);
            case "ServiceEquip":
                return after.equipment != null && after.equipment.Contains(point.operationId, StringComparer.Ordinal) &&
                    (before.equipment == null || !before.equipment.Contains(point.operationId, StringComparer.Ordinal));
            case "ServiceGuildCreate":
                return string.IsNullOrEmpty(before.guildId) && !string.IsNullOrEmpty(after.guildId);
            default:
                return false;
        }
    }

    private void OnServiceEntryCompleted(string pointId, bool accepted)
    {
        if (_done || !_actionStarted || _route == null || _index >= _route.points.Length) return;
        Point point = _route.points[_index];
        if (!string.Equals(point.pointId, pointId, StringComparison.Ordinal)) return;
        if (!accepted) { Finish("service-rejected:" + pointId); return; }
        switch (point.action)
        {
            case "ServiceEnter": break;
            case "ServiceShopBuy": _inventory?.RequestBuy(point.operationId); break;
            case "ServiceCraft": _inventory?.RequestCraft(point.operationId); break;
            case "ServiceQuestAccept": GetComponent<ClientQuestSystem>()?.RequestAccept(point.operationId); break;
            case "ServiceQuestClaim": GetComponent<ClientQuestSystem>()?.RequestClaim(point.operationId); break;
            case "ServiceGuildCreate": GetComponent<ClientGuildSystem>()?.RequestCreate(); break;
            case "ServiceEquip":
                ClientInventorySlotView equipped = _inventory?.GetSlots().FirstOrDefault(slot =>
                    string.Equals(slot.ItemId, point.operationId, StringComparison.Ordinal));
                if (equipped == null) { Finish("equip-item-unavailable:" + point.operationId); return; }
                _inventory.RequestEquip(equipped.SlotIndex);
                break;
            default: Finish("unsupported-service-action:" + point.action); return;
        }
        _interactions?.DevelopmentCloseServiceMenu();
        _result.actions.Add(point.action + ":" + pointId + ":accepted");
        _actionComplete = true;
    }

    private void OnGatherCompleted(ClientGatherResultView result)
    {
        if (_done || !_actionStarted || _route == null || _route.points[_index].action != "Gather") return;
        if (result == null || !result.IsGranted)
        { Finish("gather-rejected:" + _route.points[_index].pointId); return; }
        _result.actions.Add("Gather:" + _route.points[_index].pointId + ":granted");
        _actionComplete = true;
    }

    private void BindRuntimeSystems()
    {
        _skills ??= GetComponent<ClientSkillSystem>();
        if (_combat == null)
        {
            _combat = GetComponent<ClientCombatSystem>();
            if (_combat != null) _combat.DevelopmentEntityDiedObserved += OnEntityDiedObserved;
        }
        if (_interactions == null)
        {
            _interactions = GetComponent<WorldInteractionPresenter>();
            if (_interactions != null) _interactions.DevelopmentServiceEntryCompleted += OnServiceEntryCompleted;
        }
        if (_inventory == null)
        {
            _inventory = GetComponent<ClientInventorySystem>();
            if (_inventory != null) _inventory.GatherCompleted += OnGatherCompleted;
        }
    }

    private void DriveCombatSupport(float now)
    {
        if (_result.Mode != "gameplay" || _skills == null || _probe == null ||
            _probeReceived < now - 1f || _probe.EntityId != _client.LocalEntityId ||
            _probe.ZoneId != _client.CurrentZoneId || _probe.CurrentHealth <= 0 ||
            _probe.IsPendingRespawn || _probe.MaxHealth <= 0)
            return;

        // A Zone effect can be observed before (or without) a standalone UI skill
        // state update. Keep that authoritative evidence distinct from UI acceptance.
        foreach (SkillUseEvidence heal in _result.skillUses)
        {
            if (heal.skillId != "skill_heal" || heal.healthRiseObserved ||
                now - _started - heal.requestedAt > 5f || _probe.CurrentHealth <= heal.healthBefore)
                continue;
            heal.healthRiseObserved = true;
            heal.healthAfter = _probe.CurrentHealth;
            heal.healthObservedAt = now - _started;
            _nextHealRequestAt = Math.Max(_nextHealRequestAt, now + 20.1f);
        }
        foreach (SkillUseEvidence guard in _result.skillUses)
        {
            if (guard.skillId != "skill_guard" || guard.guardObserved ||
                now - _started - guard.requestedAt > 5f || !_probe.HasGuard)
                continue;
            guard.guardObserved = true;
            guard.guardObservedAt = now - _started;
            _nextGuardRequestAt = Math.Max(_nextGuardRequestAt, now + 10.1f);
        }
        if (_pendingSkillUse != null)
        {
            ClientSkillView pendingView = _skills.GetOrderedSkills().FirstOrDefault(view =>
                string.Equals(view.SkillId, _pendingSkillUse.skillId, StringComparison.Ordinal));
            if (!_pendingSkillUse.accepted && pendingView != null &&
                pendingView.ReceivedAtRealtime > _pendingSkillUse.priorStateReceivedAt + .001f &&
                pendingView.ServerRemainingCooldownSeconds > 0f)
            {
                _pendingSkillUse.accepted = true;
                _pendingSkillUse.acceptedAt = now - _started;
                if (_pendingSkillUse.skillId == "skill_heal")
                    _nextHealRequestAt = Math.Max(_nextHealRequestAt, now + 20.1f);
                else if (_pendingSkillUse.skillId == "skill_guard")
                    _nextGuardRequestAt = Math.Max(_nextGuardRequestAt, now + 10.1f);
            }
            if (!_pendingSkillUse.accepted && now - _started - _pendingSkillUse.requestedAt < 3f)
                return;
            if (now < _nextSkillRequestAt) return;
        }

        if (_probe.CurrentHealth < _probe.MaxHealth * .75f && now >= _nextHealRequestAt &&
            TryUseSupportSkill("skill_heal", now))
        {
            _nextHealRequestAt = now + 4f;
            return;
        }
        Point point = _rendezvousPending ? _rendezvousPoint :
            _route != null && _index >= 0 && _index < _route.points.Length ? _route.points[_index] : null;
        bool nearCombatCheckpoint = point != null &&
            (point.action == "EnemyAttack" ||
             (point.action == "Observe" && point.checkpoint != null &&
              point.checkpoint.StartsWith("enemy-", StringComparison.Ordinal)));
        if (nearCombatCheckpoint && !_probe.HasGuard &&
            _probe.CurrentHealth < _probe.MaxHealth * .9f && now >= _nextGuardRequestAt &&
            TryUseSupportSkill("skill_guard", now))
            _nextGuardRequestAt = now + 4f;
    }

    private bool TryUseSupportSkill(string skillId, float now)
    {
        ClientSkillView view = _skills.GetOrderedSkills().FirstOrDefault(candidate =>
            string.Equals(candidate.SkillId, skillId, StringComparison.Ordinal));
        if (view == null || !view.IsUnlocked || !view.IsLearned ||
            _skills.GetDisplayRemainingCooldown(view) > .1f ||
            _client.NetManager?.FirstPeer == null)
            return false;
        SkillUseEvidence evidence = new()
        {
            skillId = skillId, requestedAt = now - _started,
            healthBefore = _probe.CurrentHealth, healthAfter = _probe.CurrentHealth,
            priorStateReceivedAt = view.ReceivedAtRealtime,
        };
        _skills.RequestUse(skillId);
        _result.skillUses.Add(evidence);
        _pendingSkillUse = evidence;
        _nextSkillRequestAt = now + .75f;
        return true;
    }

    private void OnEntityDiedObserved(int entityId, int killerEntityId)
    {
        if (_done || killerEntityId != _client.LocalEntityId) return;
        GameObject enemy = NetworkEntityManager.GetEntity(entityId);
        string kind = enemy?.GetComponent<EnemyCreaturePresentation>()?.Definition?.EnemyId ?? string.Empty;
        _result.deaths.Add(new EnemyDeath
        {
            zone = _client.CurrentZoneId, entity = entityId, killer = killerEntityId,
            kind = kind, elapsed = Time.unscaledTime - _started,
        });
        if (!_done && _route != null && _index < _route.points.Length &&
            _route.points[_index].action == "EnemyAttack" &&
            entityId == _attackTargetEntityId && killerEntityId == _client.LocalEntityId)
            _attackTargetDied = true;
    }

    private Sample SampleAt(Point point, Vector3 position, float now,
        bool observePeer = false, int expectedPeerEntityId = -1)
    {
        Sample sample = new()
    {
        checkpoint = point.checkpoint, action = point.action,
        zone = _client.CurrentZoneId, entity = _client.LocalEntityId,
        health = _probe?.CurrentHealth ?? -1,
        x = position.x, y = position.y, z = position.z,
        authorityX = _probe?.PositionX ?? 0f, authorityY = _probe?.PositionY ?? 0f,
        authorityZ = _probe?.PositionZ ?? 0f, elapsed = now - _started,
    };
        int peerEntity = expectedPeerEntityId;
        if (observePeer && (peerEntity >= 0 || TryFindOtherPlayer(position, out peerEntity)))
        {
            GameObject peer = NetworkEntityManager.GetEntity(peerEntity);
            sample.peerEntity = peerEntity;
            if (peer != null && peer.GetComponent<PlayerMovement>() != null &&
                peer.GetComponent<EnemyCreaturePresentation>() == null)
            {
                sample.peerX = peer.transform.position.x;
                sample.peerY = peer.transform.position.y;
                sample.peerZ = peer.transform.position.z;
                sample.peerRenderable = peer.activeInHierarchy && peer.GetComponentsInChildren<Renderer>()
                    .Any(renderer => renderer.enabled && renderer.gameObject.activeInHierarchy);
            }
        }
        return sample;
    }

    private void WriteRuntimeDiagnostic(float now)
    {
        if (string.IsNullOrEmpty(_resultPath)) return;
        try
        {
            Point point = _route?.points != null && _index >= 0 && _index < _route.points.Length
                ? _route.points[_index] : null;
            GameObject local = _client != null && _client.HasLocalEntity
                ? NetworkEntityManager.GetEntity(_client.LocalEntityId) : null;
            Vector3 position = local != null ? local.transform.position : default;
            RuntimeDiagnostic diagnostic = new()
            {
                role = _result.Role, mode = _result.Mode,
                sessionState = _client?.CurrentSessionState.ToString() ?? "NoClient",
                failure = _result.Failure ?? string.Empty,
                pointIndex = _index, action = point?.action, checkpoint = point?.checkpoint,
                currentZone = _client?.CurrentZoneId ?? 0, localEntity = _client?.LocalEntityId ?? -1,
                hasLocalEntity = _client?.HasLocalEntity ?? false, hasLocalObject = local != null,
                awaitingAck = _awaitingAck, actionStarted = _actionStarted, capturePending = _capturePending,
                rendezvousPending = _rendezvousPending, ownReadyWritten = _ownReadyWritten,
                peerReadyObserved = _peerReadyObserved,
                rendezvousOrdinal = _ownReady?.ordinal ?? 0,
                rendezvousElapsed = _rendezvousPending ? now - _rendezvousStarted : 0f,
                elapsed = now - _started, pointElapsed = now - _pointStarted,
                probeAge = _probe == null ? -1f : now - _probeReceived,
                probeZone = _probe?.ZoneId ?? 0, probeHealth = _probe?.CurrentHealth ?? -1,
                authorityX = _probe?.PositionX ?? 0f, authorityY = _probe?.PositionY ?? 0f,
                authorityZ = _probe?.PositionZ ?? 0f,
                x = position.x, y = position.y, z = position.z,
                targetX = point?.x ?? 0f, targetY = point?.y ?? 0f,
                targetZ = point?.z ?? 0f, targetZone = point?.zone ?? 0,
                moveInputX = _client?.CurrentMoveInput.x ?? 0f,
                moveInputY = _client?.CurrentMoveInput.y ?? 0f,
            };
            if (local != null && local.TryGetComponent(out PlayerMovement localMovement))
            {
                Vector3 velocity = localMovement.Velocity;
                diagnostic.localActiveSelf = local.activeSelf;
                diagnostic.localActiveInHierarchy = local.activeInHierarchy;
                diagnostic.localMovementEnabled = localMovement.enabled;
                diagnostic.localVelocityX = velocity.x;
                diagnostic.localVelocityY = velocity.y;
                diagnostic.localVelocityZ = velocity.z;
                diagnostic.localGrounded = localMovement.IsGrounded;
                diagnostic.localSimulationPaused = localMovement.SimulationPaused;
            }
            if (local != null && TryFindOtherPlayer(position, out int peerEntity))
            {
                GameObject peer = NetworkEntityManager.GetEntity(peerEntity);
                diagnostic.peerEntity = peerEntity;
                if (peer != null)
                {
                    Vector3 peerPosition = peer.transform.position;
                    diagnostic.peerX = peerPosition.x;
                    diagnostic.peerY = peerPosition.y;
                    diagnostic.peerZ = peerPosition.z;
                    diagnostic.peerDistance = Vector3.Distance(position, peerPosition);
                    diagnostic.peerRenderable = peer.activeInHierarchy && peer.GetComponentsInChildren<Renderer>()
                        .Any(renderer => renderer.enabled && renderer.gameObject.activeInHierarchy);
                }
            }
            string path = _resultPath + ".runtime.json";
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
            string temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonUtility.ToJson(diagnostic, true));
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }
        // Diagnostics must never change route, action, or checkpoint control flow.
        catch (Exception) { }
    }

    private void BeginCheckpointCapture(Sample sample)
    {
        string directory = Path.GetFullPath(_resultPath + ".captures");
        Directory.CreateDirectory(directory);
        string name = new string((sample.checkpoint ?? "checkpoint")
            .Select(character => Path.GetInvalidFileNameChars().Contains(character) ? '_' : character).ToArray());
        _capturePath = Path.Combine(directory, _result.Role + "-" + (_result.checkpoints.Count + 1) + "-" + name + ".png");
        _captureSample = sample;
        _capturePending = true;
        _captureStarted = Time.unscaledTime;
        ScreenCapture.CaptureScreenshot(_capturePath);
    }

    private static bool IsCompletePng(string path)
    {
        try
        {
            using FileStream stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length < 1000) return false;
            byte[] prefix = new byte[8];
            if (stream.Read(prefix, 0, prefix.Length) != prefix.Length ||
                !prefix.SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return false;
            stream.Seek(-12, SeekOrigin.End);
            byte[] trailer = new byte[12];
            return stream.Read(trailer, 0, trailer.Length) == trailer.Length &&
                trailer[4] == (byte)'I' && trailer[5] == (byte)'E' &&
                trailer[6] == (byte)'N' && trailer[7] == (byte)'D';
        }
        catch (IOException) { return false; }
    }

    private void CompleteCheckpointCapture()
    {
        if (!IsCompletePng(_capturePath)) return;
        Sample sample = _captureSample;
        _capturePending = false;
        _captureSample = null;
        if (_result.Role == "B" && string.Equals(sample.checkpoint, "security-after", StringComparison.Ordinal))
        {
            Sample before = _result.checkpoints.LastOrDefault(candidate =>
                string.Equals(candidate.checkpoint, "security-probe", StringComparison.Ordinal));
            if (before == null || before.health != sample.health || before.zone != sample.zone ||
                Vector3.Distance(new Vector3(before.authorityX, before.authorityY, before.authorityZ),
                    new Vector3(sample.authorityX, sample.authorityY, sample.authorityZ)) > .25f)
            { Finish("security-victim-state-changed"); return; }
            _result.sharedObservations.Add("security-victim-position-and-health-stable");
        }
        _result.captures.Add(_capturePath);
        _result.checkpoints.Add(sample);
        _result.SessionId = _client.SessionId;
        _result.stateSnapshot = CaptureState();
        _result.stateDigest = sample.stateDigest;
        WriteResult(_resultPath + ".progress.json");
        _awaitingAck = true;
        _ackStarted = Time.unscaledTime;
    }

    private void VerifyRelogin(float now, GameObject player)
    {
        _client.SetDevelopmentAutomationMoveInput(Vector2.zero);
        if (now - _started > 100f) { Finish("relogin-probe-or-peer-timeout"); return; }
        if (now - _started < 10f) return;
        if (_probe == null || _probeReceived < now - 1f || _probe.ZoneId != _client.CurrentZoneId)
            return;
        if (string.IsNullOrEmpty(_expectedStatePath) || !File.Exists(_expectedStatePath))
        { Finish("missing-expected-state"); return; }
        Result prior = JsonUtility.FromJson<Result>(File.ReadAllText(_expectedStatePath));
        _result.stateSnapshot = CaptureState();
        _result.stateDigest = CaptureDigest();
        _result.SessionId = _client.SessionId;
        if (prior == null || !string.Equals(prior.stateDigest, _result.stateDigest, StringComparison.Ordinal))
        { Finish("relogin-state-mismatch"); return; }
        _observedZone = _client.CurrentZoneId;
        _finishAfterCapture = true;
        BeginRendezvous(new Point { checkpoint = "relogin-state", zone = _client.CurrentZoneId },
            player.transform.position, now);
    }

    private StateSnapshot CaptureState()
    {
        ClientInventorySystem inventory = _inventory ?? GetComponent<ClientInventorySystem>();
        ClientStatusSystem status = GetComponent<ClientStatusSystem>();
        ClientQuestSystem quests = GetComponent<ClientQuestSystem>();
        ClientGuildSystem guild = GetComponent<ClientGuildSystem>();
        return new StateSnapshot
        {
            gold = inventory?.Gold ?? 0,
            experience = status?.Experience ?? 0,
            level = status?.Level ?? 0,
            guildId = guild?.GuildId ?? string.Empty,
            slots = inventory?.GetSlots().Select(slot => (slot.ItemId ?? string.Empty) + ":" + slot.Count).ToArray()
                ?? Array.Empty<string>(),
            equipment = inventory == null ? Array.Empty<string>() : new[]
            {
                inventory.GetEquipped(ClientEquipmentSlot.Weapon),
                inventory.GetEquipped(ClientEquipmentSlot.Head),
                inventory.GetEquipped(ClientEquipmentSlot.Body),
            },
            quests = quests?.GetOrderedQuests().Select(quest => quest.QuestId + ":" + (int)quest.Status + ":" +
                string.Join(",", quest.Objectives.Select(objective => objective.Progress + "/" + objective.Required)))
                .OrderBy(value => value, StringComparer.Ordinal).ToArray() ?? Array.Empty<string>(),
            compendium = inventory?.GetCompendiumEntries().OrderBy(entry => entry.EntryId, StringComparer.Ordinal)
                .Select(entry => entry.EntryId + ":" + entry.IsEnemy + ":" + entry.IsDiscovered + ":" + entry.KillCount)
                .ToArray() ?? Array.Empty<string>(),
        };
    }

    private string CaptureDigest()
    {
        string canonical = JsonUtility.ToJson(CaptureState());
        using SHA256 hash = SHA256.Create();
        byte[] bytes = hash.ComputeHash(Encoding.UTF8.GetBytes(canonical));
        return BitConverter.ToString(bytes).Replace("-", string.Empty).ToLowerInvariant();
    }

    private void Next(float now)
    {
        _result.completedPoints = ++_index;
        _pointStarted = now;
        _arrived = -1;
        _actionStarted = _actionComplete = false;
        _actionBeforeState = null;
        _attackTargetEntityId = -1;
        _attackTargetDied = false;
        _enemyEvidenceRecorded = false;
        _retreatIndex = -1;
        _retreatSettledAt = -1f;
        if (_index == _route.points.Length)
            Finish(_result.Mode == "gameplay" && (_enteredHouses.Count != 6 || _exitedHouses.Count != 6)
                ? "six-house-traversal-incomplete" : null);
    }

    private void Finish(string failure)
    {
        if (_done) return;
        _done = true;
        _client?.SetDevelopmentAutomationMoveInput(Vector2.zero);
        _result.Passed = failure == null;
        _result.Failure = failure ?? string.Empty;
        if (_client != null) _result.SessionId = _client.SessionId;
        if (_client != null && _client.CurrentSessionState == Client.SessionState.Connected)
        { _result.stateSnapshot = CaptureState(); _result.stateDigest = CaptureDigest(); }
        WriteRuntimeDiagnostic(Time.unscaledTime);
        WriteResult(_resultPath);
        Debug.Log("[StarterTownStage4] " + (_result.Passed ? "PASS" : "FAIL " + failure));
        if (!Application.isEditor) Application.Quit(_result.Passed ? 0 : 1);
    }

    private void WriteResult(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
        string snapshot = JsonUtility.ToJson(_result, true);
        if (string.Equals(path, _resultPath, StringComparison.Ordinal))
        {
            // A role owns its final path; publish a complete snapshot in one rename.
            string temporary = path + ".tmp";
            File.WriteAllText(temporary, snapshot);
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }
        else File.WriteAllText(path, snapshot);
    }

    private static bool Argument(string name, out string value)
    {
        string[] args = Environment.GetCommandLineArgs();
        for (int index = 0; index + 1 < args.Length; index++)
            if (args[index] == name) { value = args[index + 1]; return true; }
        value = null;
        return false;
    }
}
#endif
