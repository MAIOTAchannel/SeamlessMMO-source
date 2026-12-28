#if UNITY_EDITOR || DEVELOPMENT_BUILD
using System;
using System.Collections.Generic;
using System.IO;
using LiteNetLib.Utils;
using NetworkPackets.Combat;
using UnityEngine;

/// <summary>明示 CLI でのみ実行する、実クライアントの StarterTown 接続受入試験です。</summary>
public sealed class StarterTownStage3ScenarioRunner : MonoBehaviour, INetworkPacketHandler
{
    [Serializable] public sealed class Route { public Point[] points; }
    [Serializable] public sealed class Point { public float x, y, z; public int zone; public string checkpoint; }
    [Serializable] public sealed class Sample
    {
        public string checkpoint;
        public int zone, entity;
        public float x, y, z, authorityX, authorityY, authorityZ, elapsed;
    }
    [Serializable] public sealed class Binding { public int from, to; public float elapsed; }
    [Serializable] public sealed class Result
    {
        public bool Passed;
        public string Failure, Mode, SessionId;
        public int completedPoints, activePoint;
        public Sample lastObservation;
        public Point target;
        public List<Sample> checkpoints = new();
        public List<Binding> bindings = new();
    }

    private Client _client;
    private Route _route;
    private string _resultPath;
    private readonly Result _result = new();
    private DevelopmentScenarioProbePacket _probe;
    private int _index, _observedZone;
    private float _started, _pointStarted, _arrived = -1, _lastProbeSent, _probeReceived;
    private bool _done, _awaitingAck;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        if (!Argument("-starterTownStage3Result", out _) || !Argument("-starterTownStage3Routes", out _)) return;
        UnityEngine.SceneManagement.SceneManager.sceneLoaded -= OnSceneLoaded;
        UnityEngine.SceneManagement.SceneManager.sceneLoaded += OnSceneLoaded;
        TryAttach();
    }

    private static void OnSceneLoaded(UnityEngine.SceneManagement.Scene scene, UnityEngine.SceneManagement.LoadSceneMode mode)
        => TryAttach();

    private static void TryAttach()
    {
        var client = FindFirstObjectByType<Client>();
        if (client != null && client.GetComponent<StarterTownStage3ScenarioRunner>() == null)
        {
            client.gameObject.AddComponent<StarterTownStage3ScenarioRunner>();
            UnityEngine.SceneManagement.SceneManager.sceneLoaded -= OnSceneLoaded;
        }
    }

    private void Awake()
    {
        _client = GetComponent<Client>();
        _client.AddPacketHandler(this);
        Argument("-starterTownStage3Result", out _resultPath);
        Argument("-starterTownStage3Routes", out string routePath);
        Argument("-starterTownStage3Mode", out string mode);
        _result.Mode = mode ?? "roundtrip";
        _started = _pointStarted = Time.unscaledTime;
        try
        {
            _route = JsonUtility.FromJson<Route>(File.ReadAllText(routePath));
            if (_route?.points == null || _route.points.Length == 0) throw new InvalidDataException("Empty route");
        }
        catch (Exception e) { Finish("route-load:" + e.GetType().Name); }
    }

    public void RegisterPacketHandlers(NetPacketProcessor processor)
        => processor.SubscribeReusable<DevelopmentScenarioProbePacket>(packet =>
        {
            if (packet.EntityId != _client.LocalEntityId) return;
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
        if (_done) return;
        float now = Time.unscaledTime;
        if (now - _pointStarted > 100) { Finish("point-timeout:" + _index); return; }
        if (_awaitingAck)
        {
            _client.SetDevelopmentAutomationMoveInput(Vector2.zero);
            if (_client.CurrentZoneId != _observedZone)
            {
                _result.bindings.Add(new Binding { from = _observedZone, to = _client.CurrentZoneId, elapsed = now - _started });
                Finish("binding-changed-while-verifying-checkpoint");
                return;
            }
            string ack = _resultPath + ".ack";
            if (File.Exists(ack) && int.TryParse(File.ReadAllText(ack), out int count) && count == _result.checkpoints.Count)
            {
                _awaitingAck = false;
                if (_result.Mode == "relogin") Finish(null); else Next(now);
            }
            return;
        }
        if (_client.CurrentSessionState != Client.SessionState.Connected || !_client.HasLocalEntity) return;
        var player = NetworkEntityManager.GetEntity(_client.LocalEntityId);
        if (player == null) return;
        var point = _route.points[_index];
        int zone = _client.CurrentZoneId;
        if (zone != _observedZone)
        {
            _result.bindings.Add(new Binding { from = _observedZone, to = zone, elapsed = now - _started });
            if (zone != point.zone)
            { Finish("unexpected-binding:" + zone + ":point:" + _index); return; }
            _observedZone = zone;
        }
        if (now - _lastProbeSent > .2f && _client.NetManager.FirstPeer != null)
        {
            _client.SendControlPacket(_client.NetManager.FirstPeer,
                new DevelopmentScenarioCommandRequestPacket { EntityId = _client.LocalEntityId, Command = 2 });
            _lastProbeSent = now;
        }
        Vector3 position = player.transform.position;
        _result.activePoint = _index;
        _result.target = point;
        _result.lastObservation ??= new Sample();
        _result.lastObservation.zone = zone;
        _result.lastObservation.entity = _client.LocalEntityId;
        _result.lastObservation.x = position.x;
        _result.lastObservation.y = position.y;
        _result.lastObservation.z = position.z;
        _result.lastObservation.authorityX = _probe?.PositionX ?? 0;
        _result.lastObservation.authorityY = _probe?.PositionY ?? 0;
        _result.lastObservation.authorityZ = _probe?.PositionZ ?? 0;
        _result.lastObservation.elapsed = now - _started;
        if (position.y < -10 || (_probe != null && (_probe.CurrentHealth <= 0 || _probe.IsPendingRespawn)))
        { Finish("fall-or-death"); return; }
        Vector2 delta = new(point.x - position.x, point.z - position.z);
        bool relogin = _result.Mode == "relogin";
        if (!relogin && (delta.magnitude > .45f || zone != point.zone))
        {
            _arrived = -1;
            _client.SetDevelopmentAutomationMoveInput(Vector2.ClampMagnitude(delta * 2, 1));
            return;
        }
        _client.SetDevelopmentAutomationMoveInput(Vector2.zero);
        bool checkpoint = !string.IsNullOrEmpty(point.checkpoint);
        if (!checkpoint) { Next(now); return; }
        if (_arrived < 0) _arrived = now;
        if (now - _arrived < 2 || _probe == null || _probeReceived < _arrived + 1 ||
            _probe.ZoneId != zone || zone != point.zone) return;
        var authority = new Vector3(_probe.PositionX, _probe.PositionY, _probe.PositionZ);
        if (Vector3.Distance(authority, position) > 1.5f) { Finish("authority-position-mismatch:" + point.checkpoint); return; }
        _result.checkpoints.Add(new Sample
        {
            checkpoint = relogin ? "same-account-relogin" : point.checkpoint, zone = zone,
            entity = _client.LocalEntityId, x = position.x, y = position.y, z = position.z,
            authorityX = authority.x, authorityY = authority.y, authorityZ = authority.z, elapsed = now - _started,
        });
        _result.SessionId = _client.SessionId;
        File.WriteAllText(_resultPath + ".progress.json", JsonUtility.ToJson(_result, true));
        _awaitingAck = true;
    }

    private void Next(float now)
    {
        _result.completedPoints = ++_index;
        _pointStarted = now;
        _arrived = -1;
        if (_index == _route.points.Length) Finish(null);
    }

    private void Finish(string failure)
    {
        if (_done) return;
        _done = true;
        _client?.SetDevelopmentAutomationMoveInput(Vector2.zero);
        _result.Passed = failure == null;
        _result.Failure = failure ?? string.Empty;
        if (!string.IsNullOrEmpty(_resultPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_resultPath)));
            File.WriteAllText(_resultPath, JsonUtility.ToJson(_result, true));
        }
        Debug.Log("[StarterTownStage3] " + (_result.Passed ? "PASS" : "FAIL " + failure));
        if (!Application.isEditor) Application.Quit(_result.Passed ? 0 : 1);
    }

    private static bool Argument(string name, out string value)
    {
        var args = Environment.GetCommandLineArgs();
        for (int i = 0; i + 1 < args.Length; i++)
            if (args[i] == name) { value = args[i + 1]; return true; }
        value = null;
        return false;
    }
}
#endif
