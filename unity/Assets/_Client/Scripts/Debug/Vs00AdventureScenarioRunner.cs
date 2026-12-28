#if UNITY_EDITOR || DEVELOPMENT_BUILD
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using LiteNetLib;
using LiteNetLib.Utils;
using NetworkPackets.Combat;
using Seamless.Networking;
using UnityEngine;

/// <summary>
/// VS-00 の実 Unity Client 用シナリオです。明示した CLI と Development/Test build の組合せでのみ
/// 動作し、通常の移動入力・ZoneBoundaryTrigger・死亡復帰を経由して結果を JSON に書き出します。
/// </summary>
public sealed class Vs00AdventureScenarioRunner : MonoBehaviour, INetworkPacketHandler
{
    private const string ScenarioArgument = "-vs00AdventureScenario";
    private const string ResultArgument = "-vs00ResultJson";
    private const string EnableArgument = "-vs00EnableSelfDeathTest";
    private const float PhaseTimeoutSec = 20f;
    private const float RespawnTimeoutSec = 8f;
    private const float RespawnExpectedDelaySec = 3f;
    private const float RespawnMinimumDelaySec = 2.8f;
    private const float RespawnMaximumDelaySec = 3.6f;
    private const float ClientPositionReconcileGraceSec = 0.35f;
    private const int RequiredRespawnTransitionCount = 1;
    private const float PositionToleranceMeters = 0.8f;

    private Client _client;
    private string _resultPath;
    private int _villageZoneId = 11;
    private int _grasslandZoneId = 12;
    private Vector3 _villageAnchor = new(152.96002f, 2.15008f, -116.49097f);
    private Vector3 _grasslandAnchor = new(152.96002f, 2.15008f, -106.49097f);
    private Phase _phase;
    private float _phaseStartedAt;
    private float _deathRequestedAt;
    private float _deathPendingObservedAt = -1f;
    private bool _villageRoundTrip;
    private bool _grasslandRoundTrip;
    private bool _questAcceptRequested;
    private int _progressProbeResponses;
    private bool _earlyDeathStateRecorded;
    private readonly Vs00RespawnTransitionTracker _respawnTransitions = new();
    private string _pendingProgressCheckpoint = string.Empty;
    private DevelopmentScenarioProbePacket _lastProbe;
    private DevelopmentProgressProbePacket _lastProgressProbe;
    private readonly ScenarioResult _result = new();

    private enum Phase
    {
        AwaitSession,
        ValidateInitialProgress,
        MoveToGrassland,
        ValidateGrasslandArrival,
        ProbeVillageDeath,
        MoveToVillage,
        ValidateVillageArrival,
        ProbeGrasslandDeath,
        Complete,
        Failed,
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        if (!TryGetArgument(ScenarioArgument, out _) || !TryGetArgument(ResultArgument, out _) ||
            !HasArgument(EnableArgument))
            return;

        Client client = FindFirstObjectByType<Client>();
        if (client != null && client.GetComponent<Vs00AdventureScenarioRunner>() == null)
            client.gameObject.AddComponent<Vs00AdventureScenarioRunner>();
    }

    private void Awake()
    {
        _client = GetComponent<Client>();
        _client?.AddPacketHandler(this);
        TryGetArgument(ResultArgument, out _resultPath);
        ReadOptionalSettings();
        _phaseStartedAt = Time.unscaledTime;
    }

    public void RegisterPacketHandlers(NetPacketProcessor processor)
    {
        processor.SubscribeReusable<DevelopmentScenarioProbePacket>(OnProbeReceived);
        processor.SubscribeReusable<DevelopmentProgressProbePacket>(OnProgressProbeReceived);
    }

    private void Update()
    {
        if (_phase is Phase.Complete or Phase.Failed || _client == null)
            return;

        bool deathInFlight = (_phase is Phase.ProbeVillageDeath or Phase.ProbeGrasslandDeath) && _deathRequestedAt > 0f;
        float deadlineStartedAt = deathInFlight ? _deathRequestedAt : _phaseStartedAt;
        float timeoutSeconds = deathInFlight ? RespawnTimeoutSec : PhaseTimeoutSec;
        if (Time.unscaledTime - deadlineStartedAt > timeoutSeconds)
        {
            Fail($"timeout:{_phase}");
            return;
        }

        switch (_phase)
        {
            case Phase.AwaitSession:
                if (_client.CurrentSessionState == Client.SessionState.Connected && _client.HasLocalEntity)
                    Begin(Phase.ValidateInitialProgress);
                break;
            case Phase.ValidateInitialProgress:
                ValidateInitialProgress();
                break;
            case Phase.MoveToGrassland:
                DriveTowardsZone(_grasslandZoneId, Vector2.up);
                break;
            case Phase.ValidateGrasslandArrival:
                if (TryValidateProgress("grassland-after-transfer"))
                    Begin(Phase.ProbeVillageDeath);
                break;
            case Phase.MoveToVillage:
                DriveTowardsZone(_villageZoneId, Vector2.down);
                break;
            case Phase.ValidateVillageArrival:
                if (TryValidateProgress("village-after-roundtrip"))
                    Begin(Phase.ProbeGrasslandDeath);
                break;
            case Phase.ProbeVillageDeath:
            case Phase.ProbeGrasslandDeath:
                ProcessDeathProbe();
                break;
        }
    }

    private void DriveTowardsZone(int targetZoneId, Vector2 input)
    {
        _client.SetDevelopmentAutomationMoveInput(input);
        if (_client.CurrentZoneId != targetZoneId || !_client.HasLocalEntity)
            return;

        _client.SetDevelopmentAutomationMoveInput(Vector2.zero);
        if (targetZoneId == _grasslandZoneId)
        {
            _villageRoundTrip = true;
            Begin(Phase.ValidateGrasslandArrival);
        }
        else
        {
            _grasslandRoundTrip = true;
            Begin(Phase.ValidateVillageArrival);
        }
    }

    private void ValidateInitialProgress()
    {
        ClientQuestSystem quests = FindFirstObjectByType<ClientQuestSystem>();
        if (quests == null)
        {
            quests = _client.GetComponent<ClientQuestSystem>();
            if (quests == null)
                quests = _client.gameObject.AddComponent<ClientQuestSystem>();
            return;
        }

        if (FindFirstObjectByType<ClientInventorySystem>() == null)
        {
            if (_client.GetComponent<ClientInventorySystem>() == null)
                _client.gameObject.AddComponent<ClientInventorySystem>();
            return;
        }

        if (!_questAcceptRequested)
        {
            quests.RequestAccept("q_slime_hunt");
            _questAcceptRequested = true;
        }

        if (TryValidateProgress("initial"))
            Begin(Phase.MoveToGrassland);
    }

    private void ProcessDeathProbe()
    {
        int expectedZoneId = _phase == Phase.ProbeVillageDeath ? _grasslandZoneId : _villageZoneId;
        if (_deathRequestedAt <= 0f)
        {
            // Gateway が source retirement を終えるまで、移動入力を止めて current zone の
            // authority snapshot を待つ。古い zone へ残った入力で合法転送を起こさない。
            _client.SetDevelopmentAutomationMoveInput(Vector2.zero);
            SendProbe();
            bool routeReady = _lastProbe != null &&
                              _lastProbe.EntityId == _client.LocalEntityId &&
                              _lastProbe.ZoneId == expectedZoneId &&
                              _lastProbe.CurrentHealth > 0 &&
                              !_lastProbe.IsPendingRespawn;
            if (!routeReady)
                return;

            // Grassland 到着直後の digest は既に検証済み。Village 側だけは往復後にも
            // 死亡直前を再確認し、初期・両到着・両復帰後を合わせて6 checkpointに保つ。
            if (_phase == Phase.ProbeGrasslandDeath && !TryValidateProgress("village-before-death"))
                return;
            // route ready に使った active snapshot を death 後の状態として扱わない。
            _lastProbe = null;
            _deathPendingObservedAt = -1f;
            _client.SendDevelopmentSelfDeathRequest();
            _deathRequestedAt = Time.unscaledTime;
            return;
        }

        // 診断要求・応答は非同期のため、最初の dead/pending を確認するまでは stale
        // active packet を早期復帰と誤認せず、入力を止めたまま待つ。
        _client.SetDevelopmentAutomationMoveInput(Vector2.zero);
        if (_client.CurrentZoneId != expectedZoneId)
        {
            _result.AddTransferDuringRespawn(expectedZoneId, _client.CurrentZoneId, false);
            Fail("transfer-during-respawn");
            return;
        }

        // 死亡直後から診断し、3 秒未満には dead/pending であることを必ず記録する。
        SendProbe();
        if (_lastProbe == null)
            return;

        bool deadOrPending = _lastProbe.IsPendingRespawn || _lastProbe.CurrentHealth <= 0;
        float deathElapsed = Time.unscaledTime - _deathRequestedAt;
        if (_deathPendingObservedAt < 0f)
        {
            if (!deadOrPending)
                return;
            _deathPendingObservedAt = Time.unscaledTime;
        }

        // dead/pending が Server authority で確認できてからだけ、境界入力を実際に流す。
        if (deadOrPending && Time.unscaledTime - _deathPendingObservedAt < 0.75f)
            _client.SetDevelopmentAutomationMoveInput(expectedZoneId == _grasslandZoneId ? Vector2.down : Vector2.up);

        // 全観測期間で dead/pending→active edge を数える。Client位置補正のgrace中も継続する。
        _respawnTransitions.Observe(deadOrPending, deathElapsed);
        if (deathElapsed < RespawnExpectedDelaySec)
        {
            if (deadOrPending && !_earlyDeathStateRecorded)
            {
                _earlyDeathStateRecorded = true;
                _result.AddEarlyDeath(_phase == Phase.ProbeVillageDeath ? "grassland" : "village", deathElapsed, deadOrPending);
            }
            if (!deadOrPending)
                Fail("early-respawn-contract");
            return;
        }

        if (deadOrPending || !_respawnTransitions.HasObservedActiveTransition)
            return;

        Vector3 authoredAnchor = _phase == Phase.ProbeVillageDeath ? _grasslandAnchor : _villageAnchor;
        if (!TryTranslateAuthoredAnchorToCurrentFrame(authoredAnchor, out Vector3 anchor))
        {
            Fail("coordinate-frame");
            return;
        }
        bool healthFull = _lastProbe.CurrentHealth == _lastProbe.MaxHealth && _lastProbe.MaxHealth > 0;
        bool effectsReset = !_lastProbe.HasGuard && !_lastProbe.HasCounterStance && _lastProbe.BarrierAmount == 0;
        bool atAnchor = Vector3.Distance(anchor, ProbeFootPosition(_lastProbe)) <= PositionToleranceMeters;
        bool clientMatchesServer = TryGetClientPosition(out Vector3 clientPosition) &&
            Vector3.Distance(clientPosition, ProbePosition(_lastProbe)) <= PositionToleranceMeters;
        float anchorDistance = Vector3.Distance(anchor, ProbeFootPosition(_lastProbe));
        bool respawnWithinExpectedWindow = _respawnTransitions.TransitionCount == RequiredRespawnTransitionCount &&
                                           _respawnTransitions.FirstActiveTransitionElapsedSeconds >= RespawnMinimumDelaySec &&
                                           _respawnTransitions.FirstActiveTransitionElapsedSeconds <= RespawnMaximumDelaySec;
        // 実復帰時刻は最初のactive packetで固定し、Client補正だけを短く待って評価する。
        if (Time.unscaledTime - _deathRequestedAt < _respawnTransitions.FirstActiveTransitionElapsedSeconds + ClientPositionReconcileGraceSec)
            return;
        _result.AddTransferDuringRespawn(expectedZoneId, expectedZoneId, true);
        bool transferBlocked = true;
        if (!respawnWithinExpectedWindow)
        {
            _result.AddDeath(_phase == Phase.ProbeVillageDeath ? "grassland" : "village", _lastProbe, anchor, anchorDistance,
                _respawnTransitions.TransitionCount, _respawnTransitions.FirstActiveTransitionElapsedSeconds, respawnWithinExpectedWindow, atAnchor,
                clientMatchesServer, effectsReset, transferBlocked, _earlyDeathStateRecorded, false);
            Fail("respawn-timing-contract");
            return;
        }
        if (!TryValidateProgress(_phase == Phase.ProbeVillageDeath ? "grassland-after-death" : "village-after-death"))
            return;

        bool pass = healthFull && effectsReset && atAnchor && clientMatchesServer && respawnWithinExpectedWindow &&
                    transferBlocked && _earlyDeathStateRecorded;
        _result.AddDeath(_phase == Phase.ProbeVillageDeath ? "grassland" : "village", _lastProbe, anchor, anchorDistance,
            _respawnTransitions.TransitionCount, _respawnTransitions.FirstActiveTransitionElapsedSeconds, respawnWithinExpectedWindow, atAnchor,
            clientMatchesServer, effectsReset, transferBlocked, _earlyDeathStateRecorded, pass);
        if (!pass)
        {
            Fail("respawn-contract");
            return;
        }

        if (_phase == Phase.ProbeVillageDeath)
            Begin(Phase.MoveToVillage);
        else
            Complete();
    }

    private float _nextProbeAt;
    private void SendProbe()
    {
        if (Time.unscaledTime < _nextProbeAt || !_client.HasLocalEntity || _client.NetManager.FirstPeer == null)
            return;

        _nextProbeAt = Time.unscaledTime + 0.12f;
        _client.SendControlPacket(_client.NetManager.FirstPeer,
            new DevelopmentScenarioCommandRequestPacket { EntityId = _client.LocalEntityId, Command = 2 });
    }

    private void OnProbeReceived(DevelopmentScenarioProbePacket packet)
    {
        if (_client == null || packet.EntityId != _client.LocalEntityId)
            return;

        _lastProbe = new DevelopmentScenarioProbePacket
        {
            EntityId = packet.EntityId,
            ZoneId = packet.ZoneId,
            PositionX = packet.PositionX,
            PositionY = packet.PositionY,
            PositionZ = packet.PositionZ,
            FootX = packet.FootX,
            FootY = packet.FootY,
            FootZ = packet.FootZ,
            CurrentHealth = packet.CurrentHealth,
            MaxHealth = packet.MaxHealth,
            HasGuard = packet.HasGuard,
            BarrierAmount = packet.BarrierAmount,
            HasCounterStance = packet.HasCounterStance,
            IsPendingRespawn = packet.IsPendingRespawn,
        };
    }

    private void OnProgressProbeReceived(DevelopmentProgressProbePacket packet)
    {
        _progressProbeResponses++;
        _lastProgressProbe = new DevelopmentProgressProbePacket
        {
            InventoryDigest = packet.InventoryDigest,
            QuestDigest = packet.QuestDigest,
            HasNonEmptyInventory = packet.HasNonEmptyInventory,
            HasQuestProgress = packet.HasQuestProgress,
        };
    }

    private bool TryValidateProgress(string checkpoint)
    {
        if (!string.Equals(_pendingProgressCheckpoint, checkpoint, StringComparison.Ordinal))
        {
            _pendingProgressCheckpoint = checkpoint;
            _lastProgressProbe = null;
            _nextProgressProbeAt = 0f;
        }

        if (_lastProgressProbe == null)
        {
            SendProgressProbe();
            return false;
        }

        if (!TryBuildClientProgress(out string inventoryDigest, out string questDigest, out bool nonEmptyInventory, out bool questProgress))
            return false;

        // 初期 state の複数 packet が Client に反映される前に比較して失敗扱いにしない。
        if (!nonEmptyInventory || !questProgress ||
            !_lastProgressProbe.HasNonEmptyInventory || !_lastProgressProbe.HasQuestProgress)
        {
            _lastProgressProbe = null;
            SendProgressProbe();
            return false;
        }

        bool matches = string.Equals(_lastProgressProbe.InventoryDigest, inventoryDigest, StringComparison.Ordinal) &&
                       string.Equals(_lastProgressProbe.QuestDigest, questDigest, StringComparison.Ordinal);
        bool requirements = _lastProgressProbe.HasNonEmptyInventory && _lastProgressProbe.HasQuestProgress &&
                            nonEmptyInventory && questProgress;
        bool passed = matches && requirements;
        _result.AddProgress(checkpoint, _lastProgressProbe, inventoryDigest, questDigest, nonEmptyInventory, questProgress, passed);
        _pendingProgressCheckpoint = string.Empty;
        if (!passed)
            Fail($"progress-snapshot:{checkpoint}");
        return passed;
    }

    private float _nextProgressProbeAt;
    private void SendProgressProbe()
    {
        if (Time.unscaledTime < _nextProgressProbeAt || _client == null || _client.NetManager.FirstPeer == null)
            return;

        _nextProgressProbeAt = Time.unscaledTime + 0.12f;
        _client.SendControlPacket(_client.NetManager.FirstPeer, new DevelopmentProgressProbeRequestPacket());
    }

    private static bool TryBuildClientProgress(out string inventoryDigest, out string questDigest, out bool nonEmptyInventory, out bool questProgress)
    {
        ClientInventorySystem inventory = FindFirstObjectByType<ClientInventorySystem>();
        ClientQuestSystem quests = FindFirstObjectByType<ClientQuestSystem>();
        if (inventory == null || quests == null)
        {
            inventoryDigest = string.Empty;
            questDigest = string.Empty;
            nonEmptyInventory = false;
            questProgress = false;
            return false;
        }

        IReadOnlyList<ClientInventorySlotView> slots = inventory.GetSlots();
        IReadOnlyList<ClientQuestView> snapshots = quests.GetOrderedQuests();
        inventoryDigest = string.Join("|", slots.OrderBy(slot => slot.SlotIndex)
            .Select(slot => $"{slot.SlotIndex}:{slot.ItemId}:{slot.Count}"));
        questDigest = string.Join("|", snapshots.OrderBy(snapshot => snapshot.QuestId, StringComparer.Ordinal)
            .Select(snapshot => $"{snapshot.QuestId}:{(int)snapshot.Status}:{string.Join(",", snapshot.Objectives.Select(objective => $"{objective.Progress}:{objective.Required}"))}"));
        nonEmptyInventory = slots.Any(slot => !string.IsNullOrEmpty(slot.ItemId) && slot.Count > 0);
        questProgress = snapshots.Any(snapshot => snapshot.Status != ClientQuestStatus.Available || snapshot.Objectives.Any(objective => objective.Progress > 0));
        return true;
    }

    private void Begin(Phase phase)
    {
        _phase = phase;
        _phaseStartedAt = Time.unscaledTime;
        _deathRequestedAt = 0f;
        _deathPendingObservedAt = -1f;
        _earlyDeathStateRecorded = false;
        _respawnTransitions.Reset();
        _lastProbe = null;
        _nextProbeAt = 0f;
        _pendingProgressCheckpoint = string.Empty;
        _lastProgressProbe = null;
        _nextProgressProbeAt = 0f;
    }

    private void Complete()
    {
        CaptureDiagnostics();
        _result.Passed = _villageRoundTrip && _grasslandRoundTrip && _result.DeathsPassed == 2 &&
                         _result.ProgressSnapshots.Count == 6 && _result.ProgressSnapshots.All(snapshot => snapshot.Passed) &&
                         _result.EarlyDeathSnapshots.Count == 2 && _result.EarlyDeathSnapshots.All(snapshot => snapshot.UnderThreeSeconds && snapshot.DeadOrPending);
        _result.Failure = _result.Passed ? string.Empty : "incomplete";
        _phase = Phase.Complete;
        WriteResultAndQuit();
    }

    private void Fail(string reason)
    {
        CaptureDiagnostics();
        _result.Passed = false;
        _result.Failure = reason;
        _phase = Phase.Failed;
        WriteResultAndQuit();
    }

    private void CaptureDiagnostics()
    {
        _result.ProgressProbeResponses = _progressProbeResponses;
        ClientInventorySystem inventory = FindFirstObjectByType<ClientInventorySystem>();
        ClientQuestSystem quests = FindFirstObjectByType<ClientQuestSystem>();
        _result.ClientInventorySlotsObserved = inventory?.GetSlots().Count ?? -1;
        _result.ClientQuestsObserved = quests?.GetOrderedQuests().Count ?? -1;
        _result.LastGatewayProgressProbeReceived = _lastProgressProbe != null;
    }

    private void WriteResultAndQuit()
    {
        try
        {
            _result.CompletedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            Directory.CreateDirectory(Path.GetDirectoryName(_resultPath) ?? ".");
            File.WriteAllText(_resultPath, JsonUtility.ToJson(_result, true));
        }
        catch (Exception exception)
        {
            Debug.LogError($"[VS00] Could not write result: {exception.Message}");
        }
        Application.Quit(_result.Passed ? 0 : 2);
    }

    private void ReadOptionalSettings()
    {
        if (TryGetArgument("-vs00VillageZoneId", out string village)) int.TryParse(village, out _villageZoneId);
        if (TryGetArgument("-vs00GrasslandZoneId", out string grassland)) int.TryParse(grassland, out _grasslandZoneId);
    }

    private static Vector3 ProbePosition(DevelopmentScenarioProbePacket probe) => new(probe.PositionX, probe.PositionY, probe.PositionZ);
    private static Vector3 ProbeFootPosition(DevelopmentScenarioProbePacket probe) => new(probe.FootX, probe.FootY, probe.FootZ);
    private bool TryTranslateAuthoredAnchorToCurrentFrame(Vector3 authoredAnchor, out Vector3 localAnchor)
    {
        localAnchor = default;
        ClientZoneCoordinateFrame frame = _client != null ? _client.GetComponent<ClientZoneCoordinateFrame>() : null;
        if (frame == null || !frame.TryGetCurrentFrame(out ZoneCoordinateFrame currentFrame) ||
            !default(ZoneCoordinateFrame).TryTranslateTo(currentFrame, authoredAnchor.x, authoredAnchor.y, authoredAnchor.z,
                out float localX, out float localY, out float localZ))
            return false;
        localAnchor = new Vector3(localX, localY, localZ);
        return true;
    }

    private bool TryGetClientPosition(out Vector3 position)
    {
        GameObject entity = _client != null && _client.HasLocalEntity
            ? NetworkEntityManager.GetEntity(_client.LocalEntityId)
            : null;
        position = entity != null ? entity.transform.position : default;
        return entity != null;
    }
    private static bool HasArgument(string name) => Array.Exists(Environment.GetCommandLineArgs(), value => string.Equals(value, name, StringComparison.OrdinalIgnoreCase));
    private static bool TryGetArgument(string name, out string value)
    {
        string[] args = Environment.GetCommandLineArgs();
        for (int i = 0; i + 1 < args.Length; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) { value = args[i + 1]; return true; }
        }
        value = string.Empty;
        return false;
    }

    [Serializable]
    private sealed class ScenarioResult
    {
        public bool Passed;
        public string Failure = string.Empty;
        public string CompletedUtc = string.Empty;
        public int DeathsPassed;
        public int ProgressProbeResponses;
        public int ClientInventorySlotsObserved;
        public int ClientQuestsObserved;
        public bool LastGatewayProgressProbeReceived;
        public DeathResult[] Deaths = new DeathResult[2];
        public RespawnTransferResult[] RespawnTransfers = new RespawnTransferResult[2];
        public List<ProgressSnapshotResult> ProgressSnapshots = new();
        public List<EarlyDeathResult> EarlyDeathSnapshots = new();
        private int _deathCount;
        public void AddTransferDuringRespawn(int expectedZoneId, int observedZoneId, bool blocked)
        {
            // progress probe の到着を待つ間は同じ死亡フェーズを複数フレーム通るため、
            // 次に確定する死亡結果の枠へ最新の観測値を上書きする。
            if (_deathCount < RespawnTransfers.Length)
                RespawnTransfers[_deathCount] = new RespawnTransferResult { ExpectedZoneId = expectedZoneId, ObservedZoneId = observedZoneId, Blocked = blocked };
        }
        public void AddEarlyDeath(string zone, float elapsedSeconds, bool deadOrPending)
        {
            EarlyDeathSnapshots.Add(new EarlyDeathResult { Zone = zone, ElapsedSeconds = elapsedSeconds, UnderThreeSeconds = elapsedSeconds < RespawnExpectedDelaySec, DeadOrPending = deadOrPending });
        }
        public void AddProgress(string checkpoint, DevelopmentProgressProbePacket gateway, string clientInventoryDigest, string clientQuestDigest, bool clientHasNonEmptyInventory, bool clientHasQuestProgress, bool passed)
        {
            ProgressSnapshots.Add(new ProgressSnapshotResult
            {
                Checkpoint = checkpoint,
                GatewayInventoryDigest = gateway.InventoryDigest,
                ClientInventoryDigest = clientInventoryDigest,
                GatewayQuestDigest = gateway.QuestDigest,
                ClientQuestDigest = clientQuestDigest,
                GatewayHasNonEmptyInventory = gateway.HasNonEmptyInventory,
                GatewayHasQuestProgress = gateway.HasQuestProgress,
                ClientHasNonEmptyInventory = clientHasNonEmptyInventory,
                ClientHasQuestProgress = clientHasQuestProgress,
                Passed = passed,
            });
        }
        public void AddDeath(string zone, DevelopmentScenarioProbePacket probe, Vector3 expectedAnchor, float anchorDistance,
            int respawnTransitionCount, float respawnTransitionElapsedSeconds, bool respawnWithinExpectedWindow,
            bool atAnchor, bool clientMatchesServer, bool effectsReset, bool transferBlocked, bool earlyDeathObserved, bool pass)
        {
            Deaths[_deathCount++] = new DeathResult { Zone = zone, ZoneId = probe.ZoneId, CurrentHealth = probe.CurrentHealth, MaxHealth = probe.MaxHealth, ExpectedAnchor = expectedAnchor, ServerPosition = ProbePosition(probe), ServerFootPosition = ProbeFootPosition(probe), AnchorDistance = anchorDistance, RespawnTransitionCount = respawnTransitionCount, RespawnTransitionElapsedSeconds = respawnTransitionElapsedSeconds, RespawnWithinExpectedWindow = respawnWithinExpectedWindow, AtAnchor = atAnchor, ClientMatchesServer = clientMatchesServer, EffectsReset = effectsReset, TransferBlockedDuringRespawn = transferBlocked, EarlyDeathObserved = earlyDeathObserved, Passed = pass };
            if (pass) DeathsPassed++;
        }
    }

    [Serializable]
    private sealed class DeathResult
    {
        public string Zone = string.Empty;
        public int ZoneId;
        public int CurrentHealth;
        public int MaxHealth;
        public Vector3 ExpectedAnchor;
        public Vector3 ServerPosition;
        public Vector3 ServerFootPosition;
        public float AnchorDistance;
        public int RespawnTransitionCount;
        public float RespawnTransitionElapsedSeconds;
        public bool RespawnWithinExpectedWindow;
        public bool AtAnchor;
        public bool ClientMatchesServer;
        public bool EffectsReset;
        public bool TransferBlockedDuringRespawn;
        public bool EarlyDeathObserved;
        public bool Passed;
    }

    [Serializable]
    private sealed class ProgressSnapshotResult
    {
        public string Checkpoint = string.Empty;
        public string GatewayInventoryDigest = string.Empty;
        public string ClientInventoryDigest = string.Empty;
        public string GatewayQuestDigest = string.Empty;
        public string ClientQuestDigest = string.Empty;
        public bool GatewayHasNonEmptyInventory;
        public bool GatewayHasQuestProgress;
        public bool ClientHasNonEmptyInventory;
        public bool ClientHasQuestProgress;
        public bool Passed;
    }

    [Serializable]
    private sealed class EarlyDeathResult
    {
        public string Zone = string.Empty;
        public float ElapsedSeconds;
        public bool UnderThreeSeconds;
        public bool DeadOrPending;
    }

    [Serializable]
    private sealed class RespawnTransferResult
    {
        public int ExpectedZoneId;
        public int ObservedZoneId;
        public bool Blocked;
    }
}

/// <summary>
/// Captures actual dead/pending-to-active edges for one requested self-death.
/// The first active edge is immutable; later re-death/recovery edges are retained for the exact-one contract.
/// </summary>
public sealed class Vs00RespawnTransitionTracker
{
    private bool _initialized;
    private bool _previousDeadOrPending;

    public int TransitionCount { get; private set; }
    public float FirstActiveTransitionElapsedSeconds { get; private set; } = -1f;
    public bool HasObservedActiveTransition => FirstActiveTransitionElapsedSeconds >= 0f;

    public void Reset()
    {
        _initialized = false;
        _previousDeadOrPending = false;
        TransitionCount = 0;
        FirstActiveTransitionElapsedSeconds = -1f;
    }

    public void Observe(bool deadOrPending, float elapsedSeconds)
    {
        if (_initialized && _previousDeadOrPending && !deadOrPending)
        {
            TransitionCount++;
            if (!HasObservedActiveTransition)
                FirstActiveTransitionElapsedSeconds = elapsedSeconds;
        }

        _initialized = true;
        _previousDeadOrPending = deadOrPending;
    }
}
#endif
