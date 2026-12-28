#if DEVELOPMENT_BUILD
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteNetLib;
using LiteNetLib.Utils;
using NetworkPackets.Combat;
using Seamless.Gameplay;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>One isolated Stage 4 negative case. Every waypoint uses ordinary movement input.</summary>
public sealed class StarterTownStage4NegativeScenarioRunner : MonoBehaviour, INetworkPacketHandler
{
    [Serializable] public sealed class Point
    {
        public float x, y, z;
        public int zone;
        public string action, pointId;
        public float waitSeconds;
    }
    [Serializable] public sealed class Route { public int schemaVersion; public Point[] points; }
    [Serializable] public sealed class Observation
    {
        public int pointIndex, zone, entity;
        public float x, y, z, authorityX, authorityY, authorityZ;
        public string action, pointId;
    }
    [Serializable] public sealed class DeathRequestObservation
    {
        public string action, pointId;
        public int zone, entity, health;
        public bool pendingRespawn;
        public float authorityX, authorityY, authorityZ, probeAgeSeconds;
    }
    [Serializable] public sealed class Result
    {
        public bool Passed, RequiresZoneRefusalTrace, TerminalDropped, Reconnected, EnemyRenderObserved;
        public int FrozenGatherRetries;
        public string Failure, Case, SessionId, InitialSessionId, Outcome, PointId;
        public int InitialZone, FinalZone, InitialCount, FinalCount, CompletedPoints;
        public long CommandEpoch, Sequence;
        public int ReleaseEnemyEntity, ReleaseAuthorityZone;
        public bool ReleaseEnemyRenderable;
        public float ReleaseEnemyX, ReleaseEnemyY, ReleaseEnemyZ;
        public int ReleaseAuthorityHealth;
        public string ReleaseCapturePath;
        public DeathRequestObservation DeathRequest;
        public List<Observation> Observations = new();
        public List<int> VisibleEnemyEntities = new();
    }

    private Client _client;
    private ClientInventorySystem _inventory;
    private WorldInteractionPresenter _interactions;
    private Route _route;
    private readonly Result _result = new();
    private string _resultPath;
    private static readonly float[] FrozenGatherRetryDelays = { .75f, 1.5f, 3f };
    private int _index, _frozenGatherRetryIndex;
    private int _deathActionEntity = -1, _deathActionZone;
    private string _deathActionSession;
    private float _pointSince, _arrived = -1f, _actionSince, _lastProbe, _probeReceived;
    private float _releaseCaptureStarted;
    private bool _done, _started, _gatherAnswered, _reconnectStarted;
    private bool _reconnectRequested, _deadRequestSent, _progressWritten, _releaseCaptureRequested;
    private bool _replayTerminal;
    private DevelopmentScenarioProbePacket _probe;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        if (!Argument("-starterTownStage4NegativeResult", out _) ||
            !Argument("-starterTownStage4NegativeRoute", out _)) return;
        SceneManager.sceneLoaded -= OnSceneLoaded;
        SceneManager.sceneLoaded += OnSceneLoaded;
        TryAttach();
    }

    private static void OnSceneLoaded(Scene scene, LoadSceneMode mode) => TryAttach();

    private static void TryAttach()
    {
        Client client = FindFirstObjectByType<Client>();
        if (client == null || client.GetComponent<StarterTownStage4NegativeScenarioRunner>() != null) return;
        client.gameObject.AddComponent<StarterTownStage4NegativeScenarioRunner>();
        SceneManager.sceneLoaded -= OnSceneLoaded;
    }

    private void Awake()
    {
        Application.runInBackground = true;
        _client = GetComponent<Client>();
        _client.AddPacketHandler(this);
        _client.ProgressCommandCompleted += OnProgressCompleted;
        _client.DevelopmentGatherTerminalDropped += OnGatherTerminalDropped;
        Argument("-starterTownStage4NegativeResult", out _resultPath);
        Argument("-starterTownStage4NegativeRoute", out string routePath);
        Argument("-starterTownStage4NegativeCase", out string caseName);
        _result.Case = caseName ?? string.Empty;
        _pointSince = Time.unscaledTime;
        try
        {
            _route = JsonUtility.FromJson<Route>(File.ReadAllText(routePath));
            if (_route == null || _route.schemaVersion != 1 || _route.points == null || _route.points.Length == 0 ||
                string.IsNullOrWhiteSpace(_result.Case)) throw new InvalidDataException("Invalid negative case route");
        }
        catch (Exception error) { Finish("route-load:" + error.GetType().Name); }
    }

    private void OnDestroy()
    {
        if (_client != null)
        {
            _client.ProgressCommandCompleted -= OnProgressCompleted;
            _client.DevelopmentGatherTerminalDropped -= OnGatherTerminalDropped;
        }
        if (_inventory != null) _inventory.GatherCompleted -= OnGatherCompleted;
        if (_interactions != null) _interactions.DevelopmentServiceProbeCompleted -= OnServiceProbeCompleted;
    }

    public void RegisterPacketHandlers(NetPacketProcessor processor)
        => processor.SubscribeReusable<DevelopmentScenarioProbePacket>(packet =>
        {
            if (_client == null || packet.EntityId != _client.LocalEntityId) return;
            _probe = new DevelopmentScenarioProbePacket
            {
                EntityId = packet.EntityId, ZoneId = packet.ZoneId,
                PositionX = packet.PositionX, PositionY = packet.PositionY, PositionZ = packet.PositionZ,
                CurrentHealth = packet.CurrentHealth, IsPendingRespawn = packet.IsPendingRespawn,
            };
            _probeReceived = Time.unscaledTime;
        });

    private void Update()
    {
        if (_done || _route == null) return;
        float now = Time.unscaledTime;
        bool waitingForRelease = _route.points[_index].action == "WaitForRelease" && _started;
        if (now - _pointSince > (waitingForRelease ? 1800f : 120f))
        { Finish("point-timeout:" + _index); return; }
        if (_reconnectStarted && !_reconnectRequested && _client.CurrentSessionState == Client.SessionState.Disconnected)
        {
            _reconnectRequested = true;
            if (!_client.BeginProgressReconnect(out string error)) Finish("reconnect-start:" + error);
            else _result.Reconnected = true;
            return;
        }
        if (_client.CurrentSessionState != Client.SessionState.Connected || !_client.HasLocalEntity)
        {
            if (now - _pointSince > 90f) Finish(_reconnectStarted ? "reconnect-not-ready" : "client-not-ready");
            return;
        }
        GameObject player = NetworkEntityManager.GetEntity(_client.LocalEntityId);
        if (player == null) return;
        BindSystems();
        if (_reconnectStarted && _reconnectRequested && _started &&
            _route.points[_index].action == "GatherLostTerminal")
        {
            AdvanceAction(_route.points[_index], now);
            return;
        }
        if (now - _lastProbe >= .2f && _client.NetManager?.FirstPeer != null)
        {
            _client.SendControlPacket(_client.NetManager.FirstPeer,
                new DevelopmentScenarioCommandRequestPacket { EntityId = _client.LocalEntityId, Command = 2 });
            _lastProbe = now;
        }

        Point point = _route.points[_index];
        // Arrival was verified before self-death. Observe the same actor while
        // death/respawn changes its transform, including before sending Gather.
        // A revived actor must never be walked back to the original node.
        if (point.action == "GatherDead" && _started)
        {
            _client.SetDevelopmentAutomationMoveInput(Vector2.zero);
            if (_client.LocalEntityId != _deathActionEntity || _client.CurrentZoneId != _deathActionZone ||
                !string.Equals(_client.SessionId, _deathActionSession, StringComparison.Ordinal))
            { Finish("dead-gather-binding-changed"); return; }
            AdvanceAction(point, now);
            return;
        }
        Vector3 position = player.transform.position;
        Vector2 delta = new(point.x - position.x, point.z - position.z);
        if (delta.magnitude > .45f || _client.CurrentZoneId != point.zone)
        {
            _arrived = -1f;
            _client.SetDevelopmentAutomationMoveInput(Vector2.ClampMagnitude(delta * 2f, 1f));
            return;
        }
        _client.SetDevelopmentAutomationMoveInput(Vector2.zero);
        if (_arrived < 0f) _arrived = now;
        bool transit = string.IsNullOrEmpty(point.action) || point.action == "Move";
        if ((!transit && now - _arrived < 1f) || _probe == null || _probe.ZoneId != point.zone ||
            Vector3.Distance(new Vector3(_probe.PositionX, _probe.PositionY, _probe.PositionZ), position) > 1.5f)
            return;

        if (!_started && point.action == "GatherDead" &&
            (_probe.EntityId != _client.LocalEntityId || now - _probeReceived >= .5f ||
             _probe.CurrentHealth <= 0 || _probe.IsPendingRespawn))
            return;

        if (!_started)
        {
            _result.Observations.Add(new Observation
            {
                pointIndex = _index, action = point.action, pointId = point.pointId,
                zone = _client.CurrentZoneId, entity = _client.LocalEntityId,
                x = position.x, y = position.y, z = position.z,
                authorityX = _probe.PositionX, authorityY = _probe.PositionY, authorityZ = _probe.PositionZ,
            });
            _result.SessionId = _client.SessionId;
            if (string.IsNullOrEmpty(_result.InitialSessionId)) _result.InitialSessionId = _client.SessionId;
            _started = true;
            _actionSince = now;
            StartAction(point);
        }
        AdvanceAction(point, now);
    }

    private void BindSystems()
    {
        if (_inventory == null)
        {
            _inventory = GetComponent<ClientInventorySystem>();
            if (_inventory != null) _inventory.GatherCompleted += OnGatherCompleted;
        }
        if (_interactions == null)
        {
            _interactions = GetComponent<WorldInteractionPresenter>();
            if (_interactions != null) _interactions.DevelopmentServiceProbeCompleted += OnServiceProbeCompleted;
        }
    }

    private void StartAction(Point point)
    {
        string action = point.action ?? string.Empty;
        if (action == "GatherDead")
        {
            if (_inventory == null) { Finish("inventory-missing"); return; }
            _result.PointId = point.pointId;
            _result.InitialZone = _client.CurrentZoneId;
            _result.InitialCount = CountMaterial(point.pointId);
            _deathActionEntity = _client.LocalEntityId;
            _deathActionZone = _client.CurrentZoneId;
            _deathActionSession = _client.SessionId;
            Debug.Log($"STAGE4_NEGATIVE_DEATH_PREPARE action=GatherDead pointIndex={_index} zone={_deathActionZone} entity={_deathActionEntity} health={_probe.CurrentHealth} probeAge={Time.unscaledTime - _probeReceived:F3}");
            _client.SendDevelopmentSelfDeathRequest();
        }
        else if (action.StartsWith("Gather", StringComparison.Ordinal))
        {
            if (_inventory == null) { Finish("inventory-missing"); return; }
            _result.PointId = point.pointId;
            _result.InitialZone = _client.CurrentZoneId;
            _result.InitialCount = CountMaterial(point.pointId);
            if (action == "GatherLostTerminal") _client.DevelopmentDropNextGatherTerminal = true;
            _inventory.RequestGather(point.pointId);
            ClientProgressPendingCommand pending = _client.PendingProgressCommand;
            if (pending == null || pending.Operation != "Gather") { Finish("gather-command-not-pending"); return; }
            _result.CommandEpoch = pending.Metadata.CommandEpoch;
            _result.Sequence = pending.Metadata.Sequence;
        }
        else if (action.StartsWith("Service", StringComparison.Ordinal))
        {
            if (_interactions == null) { Finish("interaction-presenter-missing"); return; }
            _result.PointId = point.pointId;
            _result.InitialZone = _client.CurrentZoneId;
            if (action != "ServiceDead" && !_interactions.DevelopmentProbeServiceEntry(point.pointId))
                Finish("service-probe-not-sent");
            if (action == "ServiceDead") _client.SendDevelopmentSelfDeathRequest();
        }
    }

    private void AdvanceAction(Point point, float now)
    {
        if (_done) return;
        string action = point.action ?? string.Empty;
        if (action.Length == 0 || action == "Move" || action == "Observe")
        { Next(); return; }
        if (action == "Wait" || action == "EnemyLure")
        {
            if (now - _actionSince >= Mathf.Max(1f, point.waitSeconds)) Next();
            return;
        }
        if (action == "WaitForRelease")
        {
            ObserveRenderedEnemy();
            if (_result.EnemyRenderObserved && !_progressWritten)
            {
                _progressWritten = true;
                WriteResult(_resultPath + ".progress.json");
            }
            if (File.Exists(_resultPath + ".release")) CompleteReleaseObservation(now);
            return;
        }
        if (action == "ServiceDead" && !_deadRequestSent && _probe != null &&
            _probeReceived >= _actionSince && now - _probeReceived < .5f &&
            (_probe.IsPendingRespawn || _probe.CurrentHealth <= 0) && now - _actionSince < 2.5f)
        {
            RecordDeathRequest(action, point.pointId, now);
            if (!_interactions.DevelopmentProbeServiceEntry(point.pointId)) Finish("dead-service-probe-not-sent");
            _deadRequestSent = true;
            return;
        }
        if (action == "GatherDead" && !_deadRequestSent && _probe != null &&
            _probe.EntityId == _deathActionEntity && _probe.ZoneId == _deathActionZone &&
            _probe.EntityId == _client.LocalEntityId && _probe.ZoneId == _client.CurrentZoneId &&
            _probeReceived >= _actionSince && now - _probeReceived < .5f &&
            (_probe.IsPendingRespawn || _probe.CurrentHealth <= 0) && now - _actionSince < 2.5f)
        {
            RecordDeathRequest(action, point.pointId, now);
            _inventory.RequestGather(point.pointId);
            ClientProgressPendingCommand pending = _client.PendingProgressCommand;
            if (pending == null || pending.Operation != "Gather")
            { Finish("dead-gather-command-not-pending"); return; }
            _result.CommandEpoch = pending.Metadata.CommandEpoch;
            _result.Sequence = pending.Metadata.Sequence;
            _deadRequestSent = true;
            return;
        }
        if (action == "GatherDead" && !_deadRequestSent && now - _actionSince >= 2.5f)
        { Finish("dead-gather-probe-timeout"); return; }
        if (action.StartsWith("Service", StringComparison.Ordinal))
        {
            if (_result.Outcome != null)
            {
                bool expected = action == "ServiceNear";
                if (_result.Outcome == "Timeout") Finish("service-no-terminal");
                else if (_result.Outcome == (expected ? "Accepted" : "Refused")) Next();
                else Finish("service-unexpected:" + _result.Outcome);
            }
            else if (now - _actionSince > 8f) Finish("service-timeout");
            return;
        }
        if (action == "GatherLostTerminal")
        {
            if (_replayTerminal && _client.PendingProgressCommand == null)
            {
                _result.FinalCount = CountMaterial(point.pointId);
                if (_result.FinalCount == _result.InitialCount + 1) Next();
                else Finish("lost-terminal-material-delta");
            }
            else if (now - _actionSince > 35f) Finish("lost-terminal-replay-timeout");
            return;
        }
        if (action.StartsWith("Gather", StringComparison.Ordinal))
        {
            if (!_gatherAnswered &&
                (action is "GatherFar" or "GatherOtherOwner" or "GatherGeneric") &&
                _frozenGatherRetryIndex < FrozenGatherRetryDelays.Length &&
                now - _actionSince >= FrozenGatherRetryDelays[_frozenGatherRetryIndex])
            {
                if (!_client.TryDevelopmentResendPendingGather(point.pointId, _result.CommandEpoch, _result.Sequence))
                { Finish("gather-frozen-retry-mismatch"); return; }
                _frozenGatherRetryIndex++;
                _result.FrozenGatherRetries++;
            }
            if (_gatherAnswered)
            {
                bool expected = action == "GatherNear";
                _result.FinalCount = CountMaterial(point.pointId);
                if (_result.Outcome == (expected ? "Accepted" : "Refused") &&
                    (expected ? _result.FinalCount > _result.InitialCount : _result.FinalCount == _result.InitialCount))
                    Next();
                else Finish("gather-unexpected:" + _result.Outcome);
            }
            else if (now - _actionSince > 9f && action != "GatherNear" &&
                (action != "GatherDead" || _deadRequestSent))
            {
                _result.RequiresZoneRefusalTrace = true;
                _result.Outcome = "NoTerminal";
                _result.FinalCount = CountMaterial(point.pointId);
                if (_result.FinalCount == _result.InitialCount) Next();
                else Finish("gather-refusal-material-changed");
            }
            else if (now - _actionSince > 25f) Finish("gather-timeout");
            return;
        }
        Finish("unsupported-action:" + action);
    }

    private int CountMaterial(string pointId)
    {
        if (!StarterTownGameplayCatalog.TryGetGather(pointId, out StarterTownGameplayCatalog.Point point) || _inventory == null)
            return 0;
        return _inventory.GetSlots().Where(slot => slot.ItemId == point.MaterialId).Sum(slot => (int)slot.Count);
    }

    private void ObserveRenderedEnemy()
    {
        foreach (Transform candidate in FindObjectsByType<Transform>(FindObjectsSortMode.None))
        {
            if (candidate == null || !candidate.gameObject.activeInHierarchy ||
                candidate.name.IndexOf("StarterTownSlime", StringComparison.Ordinal) < 0)
                continue;
            int id = NetworkEntityManager.GetEntityId(candidate.gameObject);
            if (id < 0 || !candidate.GetComponentsInChildren<Renderer>(true)
                .Any(renderer => renderer != null && renderer.enabled && renderer.gameObject.activeInHierarchy))
                continue;
            _result.EnemyRenderObserved = true;
            if (!_result.VisibleEnemyEntities.Contains(id)) _result.VisibleEnemyEntities.Add(id);
        }
    }

    private void RecordDeathRequest(string action, string pointId, float now)
    {
        _result.DeathRequest = new DeathRequestObservation
        {
            action = action, pointId = pointId, zone = _probe.ZoneId, entity = _probe.EntityId,
            health = _probe.CurrentHealth, pendingRespawn = _probe.IsPendingRespawn,
            authorityX = _probe.PositionX, authorityY = _probe.PositionY,
            authorityZ = _probe.PositionZ, probeAgeSeconds = now - _probeReceived,
        };
    }

    private void CompleteReleaseObservation(float now)
    {
        if (!int.TryParse(File.ReadAllText(_resultPath + ".release").Trim(), out int entityId) || entityId < 0)
        { Finish("release-enemy-identity-invalid"); return; }
        if (_releaseCaptureRequested && now - _releaseCaptureStarted > 20f)
        { Finish("release-capture-timeout"); return; }
        GameObject enemy = NetworkEntityManager.GetEntity(entityId);
        bool rendered = enemy != null && enemy.activeInHierarchy &&
            enemy.GetComponentsInChildren<Renderer>(true).Any(renderer =>
                renderer != null && renderer.enabled && renderer.gameObject.activeInHierarchy);
        bool freshAuthority = _probe != null && now - _probeReceived < .5f &&
            _probe.ZoneId == 23 && _probe.CurrentHealth > 0 && !_probe.IsPendingRespawn &&
            _client.CurrentZoneId == 23;
        if (!rendered || !freshAuthority)
        {
            if (_releaseCaptureRequested) Finish("release-enemy-or-authority-lost");
            return;
        }
        if (!_releaseCaptureRequested)
        {
            _releaseCaptureRequested = true;
            _releaseCaptureStarted = now;
            _result.ReleaseEnemyEntity = entityId;
            _result.ReleaseEnemyRenderable = true;
            _result.ReleaseEnemyX = enemy.transform.position.x;
            _result.ReleaseEnemyY = enemy.transform.position.y;
            _result.ReleaseEnemyZ = enemy.transform.position.z;
            _result.ReleaseAuthorityZone = _probe.ZoneId;
            _result.ReleaseAuthorityHealth = _probe.CurrentHealth;
            _result.ReleaseCapturePath = _resultPath + ".return.png";
            ScreenCapture.CaptureScreenshot(_result.ReleaseCapturePath);
            return;
        }
        if (!IsCompletePng(_result.ReleaseCapturePath)) return;
        Next();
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

    private void OnGatherCompleted(ClientGatherResultView result)
    {
        if (_done || !_started || result == null || _route.points[_index].action == "GatherLostTerminal") return;
        _gatherAnswered = true;
        _result.Outcome = result.IsGranted ? "Accepted" : "Refused";
    }

    private void OnProgressCompleted(ClientProgressPendingCommand pending, ProgressTerminalPacket terminal)
    {
        if (_done || _route == null || _index >= _route.points.Length ||
            _route.points[_index].action != "GatherLostTerminal" || pending?.Operation != "Gather") return;
        _replayTerminal = terminal != null && terminal.Recorded && terminal.Outcome == "Ok";
        _result.Outcome = _replayTerminal ? "ReplayedAccepted" : "ReplayRejected";
    }

    private void OnGatherTerminalDropped(ClientProgressPendingCommand pending, ProgressTerminalPacket terminal)
    {
        if (_done || _route == null || _index >= _route.points.Length ||
            _route.points[_index].action != "GatherLostTerminal" || pending?.Operation != "Gather") return;
        _result.TerminalDropped = true;
        _reconnectStarted = true;
    }

    private void OnServiceProbeCompleted(string pointId, bool accepted, string reason)
    {
        if (_done || _route == null || _index >= _route.points.Length ||
            !string.Equals(pointId, _route.points[_index].pointId, StringComparison.Ordinal)) return;
        _result.Outcome = reason is "Timeout" or "InvalidBinding" ? reason : accepted ? "Accepted" : "Refused";
    }

    private void Next()
    {
        _result.CompletedPoints = ++_index;
        if (_index >= _route.points.Length) { Finish(null); return; }
        _pointSince = Time.unscaledTime;
        _arrived = -1f;
        _started = _gatherAnswered = _deadRequestSent = _progressWritten = false;
        _frozenGatherRetryIndex = 0;
        _deathActionEntity = -1;
        _deathActionZone = 0;
        _deathActionSession = null;
        _result.Outcome = null;
    }

    private void Finish(string failure)
    {
        if (_done) return;
        _done = true;
        _client?.SetDevelopmentAutomationMoveInput(Vector2.zero);
        _result.Passed = failure == null;
        _result.Failure = failure ?? string.Empty;
        if (_client != null)
        {
            _result.SessionId = _client.SessionId;
            _result.FinalZone = _client.CurrentZoneId;
        }
        if (!string.IsNullOrEmpty(_resultPath))
            WriteResult(_resultPath);
#if !UNITY_EDITOR
        Application.Quit(_result.Passed ? 0 : 1);
#endif
    }

    private void WriteResult(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonUtility.ToJson(_result, true));
        File.Move(temporary, path);
    }

    private static bool Argument(string name, out string value)
    {
        string[] args = Environment.GetCommandLineArgs();
        for (int index = 0; index < args.Length - 1; index++)
            if (args[index] == name) { value = args[index + 1]; return true; }
        value = null;
        return false;
    }
}
#endif
