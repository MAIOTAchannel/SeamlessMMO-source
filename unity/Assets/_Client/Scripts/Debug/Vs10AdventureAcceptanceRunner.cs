#if UNITY_EDITOR || DEVELOPMENT_BUILD
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using LiteNetLib.Utils;
using NetworkPackets.Combat;
using NetworkPackets.Entity;
using UnityEngine;

/// <summary>
/// VS-10 M-01/M-03/M-05 の実 Client 受入ランナーです。
///
/// Development/Test build と明示 CLI の組合せだけで有効になります。固定 Node への移動、
/// WorldInteractionPresenter、Client の combat/equip request を通すだけであり、Gateway/Zone
/// の業務状態や位置を直接変更しません。結果は CI が回収する JSON に限定します。
/// </summary>
public sealed class Vs10AdventureAcceptanceRunner : MonoBehaviour, INetworkPacketHandler
{
    private const string ScenarioArgument = "-vs10AdventureScenario";
    private const string ResultArgument = "-vs10ResultJson";
    private const string EnableArgument = "-vs10EnableAcceptanceHarness";
    private const string M01Scenario = "m01";
    private const string M03Scenario = "m03-preaccept-recovery";
    private const string M04Scenario = "m04-checkpoint";
    private const string M05Scenario = "m05-discard-death-recovery";
    private const string M06Scenario = "m06-observer";
    private const string M07Scenario = "m07-telegraph";
    private const string M08Scenario = "m08-reconnect-roundtrip";
    private const string M04ModeArgument = "-vs10M04Mode";
    private const string M04CheckpointArgument = "-vs10M04Checkpoint";
    private const string M06BarrierArgument = "-vs10M06BarrierPath";
    private const string PreparationQuestId = "q_trail_preparation";
    private const string GuardianQuestId = "q_trail_guardian";
    private const float NodeArrivalMeters = 1.5f;
    private const float FixedNodeArrivalMeters = 0.35f;
    private const float FixedNodeSettleSeconds = 0.5f;
    private const float SurveyRouteWaypointToleranceMeters = 0.2f;
    private const float SurveyRouteWaypointSkipDistanceMeters = 5.25f;
    private const float SurveyRouteWaypointSkipStallSeconds = 2f;
    private const int MaximumConsecutiveSurveyRouteWaypointSkips = 2;
    private const float VillageRouteLocalLegMeters = 12f;
    private const float AttackRangeMeters = 2.2f;
    private const float MoveProgressEpsilonMeters = 0.05f;
    private const float MoveStallSeconds = 1.25f;
    private const float InitialMoveDetourSeconds = 4f;
    private const float MaximumMoveDetourSeconds = 12f;
    private const float PhaseTimeoutSeconds = 100f;
    private const float ScenarioTimeoutSeconds = 540f;
    private const float DeathProbeTimeoutSeconds = 8f;
    private const float RespawnExpectedDelaySeconds = 3f;
    private const float EquipNotReadyRetryDelaySeconds = 0.6f;
    private const int MaximumEquipNotReadyRetries = 4;
    private const float GuardianGuardRetrySeconds = 10.25f;
    private const float GuardianHealRetrySeconds = 20.25f;
    private const float GuardianPowerStrikeRetrySeconds = 5.25f;
    private const float GuardianSkillRequestGapSeconds = 0.5f;
    private const int GuardianHealHealthPercent = 70;
    private const float GuardianDodgeLeadSeconds = 0.12f;
    private const float GuardianDodgeAttemptWindowSeconds = 0.35f;
    // AdventureTrail の guardian definition は AttackDamage=18。armor_trail の防御値は 3。
    private const int GuardianAttackDamage = 18;
    private const int ArmorTrailDamageReduction = 3;
    private static readonly Vector3 PracticeOnePosition = new(152.96002f, 2.15008f, -82.49097f);
    private static readonly Vector3 PracticeTwoPosition = new(152.96002f, 2.15008f, -72.49097f);
    private static readonly Vector3 GuardianPosition = new(152.96002f, 2.15008f, -60.49097f);
    // AdventureTrailRouteSurvey.WriteSurvey の runtime replay 済み推奨候補を逆順にしたものです。
    // 同一平面方向の連続 grid edge だけを縮約し、方向が変わる point はすべて残します。
    private static readonly Vector3[] RequesterRouteFromRespawn =
    {
        new(152.96002f, 2.15008f, -110.49097f), new(152.96002f, 2.15008f, -109.49097f),
        new(123.96002f, 7.50631f, -109.49097f), new(123.96002f, 7.10123f, -110.49097f),
        new(121.96002f, 7.18180f, -110.49097f), new(121.96002f, 6.26197f, -112.49097f),
        new(119.96002f, 6.70525f, -112.49097f), new(119.96002f, 6.17087f, -113.49097f),
        new(115.96002f, 5.32158f, -113.49097f), new(115.96002f, 5.56775f, -114.49097f),
        new(101.96002f, 7.47906f, -114.49097f), new(101.96002f, 7.42262f, -115.49097f),
        new(99.96002f, 7.41131f, -115.49097f), new(99.96002f, 6.36893f, -118.49097f),
        new(95.96002f, 6.19622f, -118.49097f), new(95.96002f, 6.76506f, -120.49097f),
        new(94.96002f, 6.40144f, -120.49097f), new(94.96002f, 6.86283f, -121.49097f),
        new(77.96002f, 5.70644f, -121.49097f), new(77.96002f, 5.74216f, -122.49097f),
        new(75.96004f, 5.74377f, -122.49101f), new(75.96002f, 5.87616f, -123.49097f),
        new(72.96002f, 5.78893f, -123.49097f), new(71.96004f, 5.76171f, -123.49102f),
        new(71.96002f, 5.85605f, -124.49097f), new(69.96002f, 5.79234f, -124.49097f),
        new(69.96002f, 5.91895f, -125.49097f), new(65.96002f, 5.77706f, -125.49097f),
        new(65.96002f, 5.84010f, -126.49097f), new(63.96002f, 5.77290f, -126.49097f),
        new(63.96002f, 5.73148f, -127.49097f), new(61.96002f, 5.71049f, -127.49097f),
        new(61.96002f, 5.57971f, -128.49097f), new(60.96002f, 5.56022f, -128.49097f),
        new(60.96002f, 5.61392f, -129.49097f), new(58.96002f, 5.55615f, -129.49097f),
        new(58.96002f, 5.55637f, -130.49097f), new(57.96002f, 5.55870f, -130.49097f),
        new(57.96002f, 5.52539f, -132.49097f), new(56.96002f, 5.53056f, -132.49097f),
        new(56.96002f, 5.38945f, -135.49097f), new(54.96002f, 5.09321f, -135.49097f),
        new(54.96002f, 4.31242f, -141.49097f), new(53.96002f, 4.01827f, -141.49097f),
        new(53.96002f, 3.98211f, -142.49100f), new(52.96002f, 3.68375f, -142.49100f),
        new(52.96002f, 3.29395f, -146.49100f), new(51.96002f, 2.85863f, -146.49100f),
        new(51.96002f, 2.96414f, -152.49100f), new(46.96002f, 2.32393f, -152.49100f),
        new(46.96002f, 2.37804f, -156.49100f), new(44.96002f, 2.19713f, -156.49100f),
        new(44.96002f, 2.20871f, -157.49100f), new(44.96004f, 2.10302f, -158.49103f),
        new(45.96002f, 2.19340f, -158.49100f), new(50.96005f, 2.55867f, -158.49103f),
        new(51.96002f, 2.62659f, -158.49100f), new(53.96004f, 2.77531f, -158.49103f),
        new(54.96002f, 2.87321f, -158.49100f), new(55.96005f, 2.90252f, -158.49103f),
        new(56.96002f, 3.01004f, -158.49100f), new(57.96005f, 3.06657f, -158.49103f),
        new(58.96002f, 3.14572f, -158.49100f), new(61.96006f, 3.36665f, -158.49106f),
        new(62.96006f, 3.45362f, -158.49103f), new(62.96005f, 3.43249f, -159.49103f),
    };

    private Client _client;
    private ClientQuestSystem _quests;
    private ClientInventorySystem _inventory;
    private ClientStatusSystem _status;
    private ClientSkillSystem _skills;
    private WorldInteractionPresenter _interactions;
    private ClientCombatSystem _combat;
    private FrostMenuShellPresenter _commandMenu;
    private FrostBagPage _bagMenu;
    private string _resultPath = string.Empty;
    private string _scenario = string.Empty;
    private string _m04Mode = string.Empty;
    private string _m04Checkpoint = string.Empty;
    private string _m06BarrierPath = string.Empty;
    private Phase _phase;
    private float _phaseStartedAt;
    private float _scenarioStartedAt;
    private float _nextGuardianGuardAt;
    private float _nextGuardianHealAt;
    private float _nextGuardianPowerStrikeAt;
    private float _nextGuardianSkillRequestAt;
    private float _guardianDodgeDueAt = -1f;
    private int _guardianDodgeEntityId = -1;
    private int _guardianDodgeSpawnGeneration = -1;
    private long _guardianDodgeActionId = -1;
    private int _unarmoredDamage = -1;
    private int _armoredDamage = -1;
    private int _defenseGuardianEntityId = -1;
    private int _defenseGuardianSpawnGeneration = -1;
    private int _defenseSampleGuardianEntityId = -1;
    private int _defenseSampleGuardianSpawnGeneration = -1;
    private int _defenseIgnoredAttackerDamageCount;
    private bool _guardianTargetAwaitingReacquire;
    private int _guardianTargetReacquireCount;
    private int _guardianTargetMissingFrames;
    private int _guardianAttackRequestCount;
    private int _guardianDodgeRequestCount;
    private int _guardianDodgeScheduleCount;
    private int _guardianDodgeMissedWindowCount;
    private int _guardianGuardRequestCount;
    private int _guardianHealRequestCount;
    private int _guardianPowerStrikeRequestCount;
    private int _guardianLocalDeathCount;
    private int _guardianLocalRespawnCount;
    private int _guardianRespawnPhaseDeadlineExtensionCount;
    private int _guardianMissingRecoveryMoveFrameCount;
    private int _guardianLastKnownHealth = -1;
    private int _guardianLastKnownMaxHealth = -1;
    private bool _guardianLocalDeathObserved;
    private bool _guardianRespawnPhaseDeadlineExtended;
    private bool _guardianMissingRecoveryReachedSpawn;
    private Vector3 _lastGuardianAttackTarget;
    private bool _awaitingOperation;
    private bool _discardRequested;
    private float _deathRequestedAt;
    private float _nextDeathProbeAt;
    private bool _deathPendingObserved;
    private DevelopmentScenarioProbePacket _lastDeathProbe;
    private int _m06GuardianEntityId = -1;
    private float _m06GuardianDespawnedAt = -1f;
    private bool _m06GuardianSpawned;
    private bool _m06GuardianDespawned;
    private bool _m06GuardianRespawned;
    private bool _m06BarrierWritten;
    private bool _guardianTelegraphSubscribed;
    private float _nextM07PingAt;
    private Vector3 _navigationTarget;
    private float _lastNavigationDistance;
    private float _lastNavigationProgressAt;
    private float _detourUntil;
    private float _nextDetourDuration = InitialMoveDetourSeconds;
    private int _detourHeadingIndex = -1;
    private int _detourCount;
    private int _villageRouteWaypointIndex = -1;
    private int _surveyRouteWaypointSkipCount;
    private int _consecutiveSurveyRouteWaypointSkipCount;
    private int _lastSkippedSurveyRouteWaypointIndex = -1;
    private float _lastSkippedSurveyRouteWaypointDistance = -1f;
    private readonly List<SurveyRouteWaypointSkip> _surveyRouteWaypointSkips = new();
    private string _villageRouteTargetNodeId = string.Empty;
    private string _settledNodeId = string.Empty;
    private float _fixedNodeSettleUntil;
    private Vector3 _lastNavigationPosition;
    private float _lastNavigationRemainingDistance = -1f;
    private Vector2 _lastNavigationDirectInput;
    private Vector2 _lastNavigationDetourInput;
    private Vector2 _lastNavigationInput;
    private bool _hasNavigationTarget;
    private string _equipUiOperation = string.Empty;
    private string _lastEquipUiReadiness = string.Empty;
    private int _equipUiReadinessChecks;
    private int _equipUiClickAttempts;
    private int _equipUiRowClickAttempts;
    private int _equipUiActionClickAttempts;
    private bool _equipUiRowSelected;
    private int _equipNotReadyRetries;
    private float _nextEquipAttemptAt;
    private readonly List<int> _m07PingSamples = new();
    private readonly Dictionary<string, M07TelegraphTrace> _m07Telegraphs = new(StringComparer.Ordinal);
    private readonly List<AdventureOperationTrace> _adventureOperationTrace = new();
    private string _expectedOperation = string.Empty;
    private readonly Result _result = new();

    private enum Phase
    {
        AwaitClient,
        MoveToRequesterForAcceptance,
        AcceptPreparation,
        MoveToOre,
        GatherOre,
        MoveToFiber,
        GatherFiber,
        MoveToPracticeOne,
        DefeatPracticeOne,
        MoveToPracticeTwo,
        DefeatPracticeTwo,
        MoveToCraftingStation,
        CraftArmor,
        EquipArmor,
        M05UnequipArmor,
        M05DiscardArmor,
        M05MoveToOre,
        M05GatherOre,
        M05MoveToFiber,
        M05GatherFiber,
        M05MoveToCraftingStation,
        M05CraftArmor,
        M05EquipArmor,
        MoveToRequesterForPreparationClaim,
        ClaimPreparation,
        AcceptGuardian,
        MoveToGuardian,
        M05RequestDeath,
        M06MoveToOre,
        M06GatherOre,
        M06MoveToGuardian,
        M06ObserveGuardian,
        M08MoveToGrassland,
        M08ValidateGrassland,
        M08MoveToVillage,
        M08ValidateVillage,
        UnequipForDefenseComparison,
        ObserveUnarmoredGuardianHit,
        ReequipForDefenseComparison,
        ObserveArmoredGuardianHit,
        DefeatGuardian,
        MoveToRequesterForGuardianClaim,
        ClaimGuardian,
        MoveToRequesterForM03Acceptance,
        M03AcceptAfterPreconditions,
        M03ValidateRecovery,
        Complete,
        Failed,
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        if (!TryGetArgument(ScenarioArgument, out string scenario) ||
            (!string.Equals(scenario, M01Scenario, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(scenario, M03Scenario, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(scenario, M04Scenario, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(scenario, M05Scenario, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(scenario, M06Scenario, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(scenario, M07Scenario, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(scenario, M08Scenario, StringComparison.OrdinalIgnoreCase)) ||
            !TryGetArgument(ResultArgument, out _) || !HasArgument(EnableArgument))
            return;

        Client client = FindFirstObjectByType<Client>();
        if (client != null && client.GetComponent<Vs10AdventureAcceptanceRunner>() == null)
            client.gameObject.AddComponent<Vs10AdventureAcceptanceRunner>();
    }

    private void Awake()
    {
        _client = GetComponent<Client>();
        _client?.AddPacketHandler(this);
        TryGetArgument(ResultArgument, out _resultPath);
        TryGetArgument(ScenarioArgument, out _scenario);
        TryGetArgument(M04ModeArgument, out _m04Mode);
        TryGetArgument(M04CheckpointArgument, out _m04Checkpoint);
        TryGetArgument(M06BarrierArgument, out _m06BarrierPath);
        _scenarioStartedAt = Time.unscaledTime;
        Begin(Phase.AwaitClient);
    }

    private void OnDestroy()
    {
        if (_client != null)
            _client.AdventureOperationCompleted -= OnAdventureOperationCompleted;
        if (_combat != null && _guardianTelegraphSubscribed)
            _combat.DevelopmentGuardianTelegraphObserved -= OnGuardianTelegraphObserved;
    }

    private void Update()
    {
        if (_phase is Phase.Complete or Phase.Failed || _client == null)
            return;

        if (Time.unscaledTime - _scenarioStartedAt > (IsM06 ? 700f : ScenarioTimeoutSeconds))
        {
            Fail("scenario-timeout");
            return;
        }
        if (Time.unscaledTime - _phaseStartedAt > PhaseTimeoutSeconds)
        {
            Fail($"phase-timeout:{_phase}");
            return;
        }

        ResolveSystems();
        CaptureM07Telemetry();
        switch (_phase)
        {
            case Phase.AwaitClient:
                if (IsReady())
                {
                    if (IsM04Restore)
                        FinishM04Restore();
                    else if (IsM06)
                        BeginM06Observer();
                    else if (IsM08)
                        Begin(Phase.M08MoveToGrassland);
                    else
                        Begin(IsM03 ? Phase.MoveToOre : Phase.MoveToRequesterForAcceptance);
                }
                break;
            case Phase.MoveToRequesterForAcceptance:
                if (MoveToNode(AdventureWorldLayout.RequesterNodeId)) Begin(Phase.AcceptPreparation);
                break;
            case Phase.AcceptPreparation:
                BeginNodeOperation(AdventureWorldLayout.RequesterNodeId, "accept-preparation", () => HasQuest(PreparationQuestId, ClientQuestStatus.Active), Phase.MoveToOre);
                break;
            case Phase.MoveToOre:
                if (MoveToNode(AdventureWorldLayout.IronOreNodeId)) Begin(Phase.GatherOre);
                break;
            case Phase.GatherOre:
                RepeatNodeOperationUntil(AdventureWorldLayout.IronOreNodeId, "gather-ore", () => IsM03
                    ? _inventory.GetItemCount(AdventureWorldLayout.IronOreContentId) >= 3
                    : ObjectiveProgress(PreparationQuestId, 0) >= 3, Phase.MoveToFiber);
                break;
            case Phase.MoveToFiber:
                if (MoveToNode(AdventureWorldLayout.FiberNodeId)) Begin(Phase.GatherFiber);
                break;
            case Phase.GatherFiber:
                RepeatNodeOperationUntil(AdventureWorldLayout.FiberNodeId, "gather-fiber", () => IsM03
                    ? _inventory.GetItemCount(AdventureWorldLayout.FiberContentId) >= 2
                    : ObjectiveProgress(PreparationQuestId, 1) >= 2, IsM03 ? Phase.MoveToCraftingStation : Phase.MoveToPracticeOne,
                    "gather-complete");
                break;
            case Phase.MoveToPracticeOne:
                if (MoveToPosition(PracticeOnePosition)) Begin(Phase.DefeatPracticeOne);
                break;
            case Phase.DefeatPracticeOne:
                FightAt(PracticeOnePosition, () => ObjectiveProgress(PreparationQuestId, 2) >= 1, Phase.MoveToPracticeTwo);
                break;
            case Phase.MoveToPracticeTwo:
                if (MoveToPosition(PracticeTwoPosition)) Begin(Phase.DefeatPracticeTwo);
                break;
            case Phase.DefeatPracticeTwo:
                FightAt(PracticeTwoPosition, () => ObjectiveProgress(PreparationQuestId, 2) >= 2, Phase.MoveToCraftingStation);
                break;
            case Phase.MoveToCraftingStation:
                if (MoveToNode(AdventureWorldLayout.CraftingStationNodeId)) Begin(Phase.CraftArmor);
                break;
            case Phase.CraftArmor:
                BeginNodeOperation(AdventureWorldLayout.CraftingStationNodeId, "craft-armor", () => IsM03
                    ? _inventory.GetItemCount("armor_trail") > 0 || string.Equals(_inventory.GetEquipped(ClientEquipmentSlot.Body), "armor_trail", StringComparison.Ordinal)
                    : ObjectiveProgress(PreparationQuestId, 3) >= 1, Phase.EquipArmor, "craft-complete");
                break;
            case Phase.EquipArmor:
                if (IsM03) BeginEquipOperationForM03(); else BeginEquipOperation();
                break;
            case Phase.M05UnequipArmor:
                BeginM05UnequipOperation();
                break;
            case Phase.M05DiscardArmor:
                DiscardM05Armor();
                break;
            case Phase.M05MoveToOre:
                if (MoveToNode(AdventureWorldLayout.IronOreNodeId)) Begin(Phase.M05GatherOre);
                break;
            case Phase.M05GatherOre:
                RepeatNodeOperationUntil(AdventureWorldLayout.IronOreNodeId, "m05-regather-ore",
                    () => _inventory.GetItemCount(AdventureWorldLayout.IronOreContentId) >= 3, Phase.M05MoveToFiber);
                break;
            case Phase.M05MoveToFiber:
                if (MoveToNode(AdventureWorldLayout.FiberNodeId)) Begin(Phase.M05GatherFiber);
                break;
            case Phase.M05GatherFiber:
                RepeatNodeOperationUntil(AdventureWorldLayout.FiberNodeId, "m05-regather-fiber",
                    () => _inventory.GetItemCount(AdventureWorldLayout.FiberContentId) >= 2, Phase.M05MoveToCraftingStation);
                break;
            case Phase.M05MoveToCraftingStation:
                if (MoveToNode(AdventureWorldLayout.CraftingStationNodeId)) Begin(Phase.M05CraftArmor);
                break;
            case Phase.M05CraftArmor:
                BeginNodeOperation(AdventureWorldLayout.CraftingStationNodeId, "m05-recraft-armor",
                    () => _inventory.GetItemCount("armor_trail") > 0, Phase.M05EquipArmor);
                break;
            case Phase.M05EquipArmor:
                BeginEquipOperationForM05();
                break;
            case Phase.MoveToRequesterForPreparationClaim:
                if (MoveToNode(AdventureWorldLayout.RequesterNodeId)) Begin(Phase.ClaimPreparation);
                break;
            case Phase.ClaimPreparation:
                BeginNodeOperation(AdventureWorldLayout.RequesterNodeId, "claim-preparation", () => HasQuest(PreparationQuestId, ClientQuestStatus.Claimed), Phase.AcceptGuardian,
                    "preparation-claimed");
                break;
            case Phase.AcceptGuardian:
                BeginNodeOperation(AdventureWorldLayout.RequesterNodeId, "accept-guardian", () => HasQuest(GuardianQuestId, ClientQuestStatus.Active), Phase.MoveToGuardian);
                break;
            case Phase.MoveToGuardian:
                if (MoveToPosition(GuardianPosition)) Begin(IsM05 ? Phase.M05RequestDeath : Phase.UnequipForDefenseComparison);
                break;
            case Phase.M05RequestDeath:
                ProcessM05Death();
                break;
            case Phase.M06MoveToOre:
                if (MoveToNode(AdventureWorldLayout.IronOreNodeId)) Begin(Phase.M06GatherOre);
                break;
            case Phase.M06GatherOre:
                RepeatNodeOperationUntil(AdventureWorldLayout.IronOreNodeId, "m06-b-gather-ore",
                    () => _inventory.GetItemCount(AdventureWorldLayout.IronOreContentId) >= 1, Phase.M06MoveToGuardian);
                break;
            case Phase.M06MoveToGuardian:
                if (MoveToPosition(GuardianPosition)) Begin(Phase.M06ObserveGuardian);
                break;
            case Phase.M06ObserveGuardian:
                ObserveM06Guardian();
                break;
            case Phase.M08MoveToGrassland:
                DriveM08Zone(12, Vector2.up, Phase.M08ValidateGrassland);
                break;
            case Phase.M08ValidateGrassland:
                if (CaptureM08Snapshot())
                {
                    Record("m08-grassland-arrival", true, "real-zone-transfer-and-authoritative-sync");
                    Begin(Phase.M08MoveToVillage);
                }
                break;
            case Phase.M08MoveToVillage:
                DriveM08Zone(11, Vector2.down, Phase.M08ValidateVillage);
                break;
            case Phase.M08ValidateVillage:
                if (CaptureM08Snapshot())
                {
                    Record("m08-village-roundtrip", true, "real-zone-transfer-and-authoritative-sync");
                    FinishM08();
                }
                break;
            case Phase.UnequipForDefenseComparison:
                BeginUnequipOperation();
                break;
            case Phase.ObserveUnarmoredGuardianHit:
                ObserveGuardianDamage(armored: false, Phase.ReequipForDefenseComparison);
                break;
            case Phase.ReequipForDefenseComparison:
                BeginEquipOperationForComparison();
                break;
            case Phase.ObserveArmoredGuardianHit:
                ObserveGuardianDamage(armored: true, Phase.DefeatGuardian);
                break;
            case Phase.DefeatGuardian:
                FightAt(GuardianPosition, () => ObjectiveProgress(GuardianQuestId, 0) >= 1, Phase.MoveToRequesterForGuardianClaim,
                    "guardian-killed");
                break;
            case Phase.MoveToRequesterForGuardianClaim:
                if (MoveToNode(AdventureWorldLayout.RequesterNodeId)) Begin(Phase.ClaimGuardian);
                break;
            case Phase.ClaimGuardian:
                BeginNodeOperation(AdventureWorldLayout.RequesterNodeId, "claim-guardian", () => HasQuest(GuardianQuestId, ClientQuestStatus.Claimed), Phase.Complete,
                    "guardian-claimed");
                break;
            case Phase.MoveToRequesterForM03Acceptance:
                if (MoveToNode(AdventureWorldLayout.RequesterNodeId)) Begin(Phase.M03AcceptAfterPreconditions);
                break;
            case Phase.M03AcceptAfterPreconditions:
                BeginNodeOperation(AdventureWorldLayout.RequesterNodeId, "m03-accept-after-preconditions", () => HasQuest(PreparationQuestId, ClientQuestStatus.Active), Phase.M03ValidateRecovery);
                break;
            case Phase.M03ValidateRecovery:
                FinishM03();
                break;
        }
    }

    private void ResolveSystems()
    {
        _quests ??= FindFirstObjectByType<ClientQuestSystem>();
        _inventory ??= FindFirstObjectByType<ClientInventorySystem>();
        _status ??= FindFirstObjectByType<ClientStatusSystem>();
        _skills ??= FindFirstObjectByType<ClientSkillSystem>();
        _interactions ??= FindFirstObjectByType<WorldInteractionPresenter>();
        _commandMenu ??= FindFirstObjectByType<FrostMenuShellPresenter>();
        _bagMenu ??= FindFirstObjectByType<FrostBagPage>();
        if (_combat == null)
            _combat = FindFirstObjectByType<ClientCombatSystem>();
        if (_combat != null && !_guardianTelegraphSubscribed)
        {
            _combat.DevelopmentGuardianTelegraphObserved += OnGuardianTelegraphObserved;
            _guardianTelegraphSubscribed = true;
        }
        if (_client != null)
        {
            _client.AdventureOperationCompleted -= OnAdventureOperationCompleted;
            _client.AdventureOperationCompleted += OnAdventureOperationCompleted;
        }
    }

    private bool IsReady()
        => _client.CurrentSessionState == Client.SessionState.Connected && _client.HasLocalEntity &&
           _client.IsAdventureOperationMode && _quests != null && _inventory != null && _interactions != null;

    private bool MoveToNode(string nodeId)
    {
        AdventureTrailNodeMarker marker = FindMarker(nodeId);
        if (marker == null)
        {
            Fail($"missing-scene-marker:{nodeId}");
            return false;
        }

        return IsVillageRouteNode(nodeId)
            ? MoveToVillageNode(nodeId, marker.transform.position)
            : MoveToFixedNode(nodeId, marker.transform.position);
    }

    private bool MoveToVillageNode(string nodeId, Vector3 target)
    {
        GameObject player = _client.HasLocalEntity ? NetworkEntityManager.GetEntity(_client.LocalEntityId) : null;
        if (player == null)
            return false;

        Vector3 localDelta = target - player.transform.position;
        localDelta.y = 0f;
        bool isNearVillageTarget = localDelta.sqrMagnitude <= VillageRouteLocalLegMeters * VillageRouteLocalLegMeters;
        if (!string.Equals(_villageRouteTargetNodeId, nodeId, StringComparison.Ordinal) ||
            (_villageRouteWaypointIndex >= RequesterRouteFromRespawn.Length && !isNearVillageTarget))
        {
            _villageRouteTargetNodeId = nodeId;
            _villageRouteWaypointIndex = isNearVillageTarget ? RequesterRouteFromRespawn.Length : -1;
            _consecutiveSurveyRouteWaypointSkipCount = 0;
        }

        // 東側からは、survey が runtime replay 済みの入口へまず直進入力だけで寄せる。
        // 入口以降は同じ survey route を通るため、汎用 detour で村の外へ逸脱しない。
        if (_villageRouteWaypointIndex < 0)
        {
            if (!MoveToPosition(RequesterRouteFromRespawn[0], SurveyRouteWaypointToleranceMeters, allowDetour: false))
                return false;
            _villageRouteWaypointIndex = 1;
        }
        while (_villageRouteWaypointIndex < RequesterRouteFromRespawn.Length)
        {
            int waypointIndex = _villageRouteWaypointIndex;
            if (!MoveToPosition(
                    RequesterRouteFromRespawn[waypointIndex],
                    SurveyRouteWaypointToleranceMeters,
                    allowDetour: false))
            {
                if (CanSkipStalledIntermediateSurveyWaypoint(waypointIndex))
                {
                    if (!CanTakeSurveyRouteWaypointSkip(_consecutiveSurveyRouteWaypointSkipCount))
                    {
                        Fail($"reverse-route-unreachable:skip-cap:index={waypointIndex};distance={_lastNavigationRemainingDistance:0.###}");
                        return false;
                    }
                    _surveyRouteWaypointSkipCount++;
                    _consecutiveSurveyRouteWaypointSkipCount++;
                    _lastSkippedSurveyRouteWaypointIndex = waypointIndex;
                    _lastSkippedSurveyRouteWaypointDistance = _lastNavigationRemainingDistance;
                    _surveyRouteWaypointSkips.Add(new SurveyRouteWaypointSkip
                    {
                        Index = waypointIndex,
                        Distance = _lastSkippedSurveyRouteWaypointDistance,
                    });
                    _villageRouteWaypointIndex++;
                    // reverse traversal can meet a one-way lip. Only this known nearby intermediate point
                    // is skipped; the next surveyed point remains the bounded MoveInput target.
                    ResetNavigation();
                    Record("navigation-survey-waypoint-skip", true,
                        $"index={waypointIndex};distance={_lastSkippedSurveyRouteWaypointDistance:0.###}");
                }
                return false;
            }
            _villageRouteWaypointIndex++;
            _consecutiveSurveyRouteWaypointSkipCount = 0;
        }
        return MoveToFixedNode(nodeId, target);
    }

    private bool CanSkipStalledIntermediateSurveyWaypoint(int waypointIndex)
        => CanSkipStalledIntermediateSurveyWaypoint(
            waypointIndex,
            RequesterRouteFromRespawn.Length,
            _hasNavigationTarget,
            _lastNavigationRemainingDistance,
            Time.unscaledTime - _lastNavigationProgressAt);

    /// <summary>reverse-only の段差を越える例外は、最終 endpoint を含めず、近傍で完全に停止した中間 survey point に限る。</summary>
    public static bool CanSkipStalledIntermediateSurveyWaypoint(
        int waypointIndex,
        int waypointCount,
        bool hasNavigationTarget,
        float remainingDistance,
        float progressAgeSeconds)
        => waypointIndex >= 0 && waypointIndex < waypointCount - 1 && hasNavigationTarget &&
           remainingDistance <= SurveyRouteWaypointSkipDistanceMeters &&
           progressAgeSeconds >= SurveyRouteWaypointSkipStallSeconds;

    public static bool CanTakeSurveyRouteWaypointSkip(int consecutiveSkipCount)
        => consecutiveSkipCount >= 0 && consecutiveSkipCount < MaximumConsecutiveSurveyRouteWaypointSkips;

    private bool MoveToFixedNode(string nodeId, Vector3 target)
    {
        if (!MoveToPosition(target, FixedNodeArrivalMeters))
        {
            _settledNodeId = string.Empty;
            _fixedNodeSettleUntil = 0f;
            return false;
        }

        if (!string.Equals(_settledNodeId, nodeId, StringComparison.Ordinal))
        {
            _settledNodeId = nodeId;
            _fixedNodeSettleUntil = Time.unscaledTime + FixedNodeSettleSeconds;
            return false;
        }
        return Time.unscaledTime >= _fixedNodeSettleUntil;
    }

    private static bool IsVillageRouteNode(string nodeId)
        => string.Equals(nodeId, AdventureWorldLayout.RequesterNodeId, StringComparison.Ordinal) ||
           string.Equals(nodeId, AdventureWorldLayout.CraftingStationNodeId, StringComparison.Ordinal);

    private bool MoveToPosition(Vector3 target, float arrivalMeters = NodeArrivalMeters, bool allowDetour = true)
    {
        GameObject player = _client.HasLocalEntity ? NetworkEntityManager.GetEntity(_client.LocalEntityId) : null;
        if (player == null)
            return false;

        Vector3 delta = target - player.transform.position;
        delta.y = 0f;
        _lastNavigationPosition = player.transform.position;
        _lastNavigationRemainingDistance = delta.magnitude;
        if (delta.sqrMagnitude <= arrivalMeters * arrivalMeters)
        {
            ResetNavigation();
            _client.SetDevelopmentAutomationMoveInput(Vector2.zero);
            return true;
        }
        _client.SetDevelopmentAutomationMoveInput(ResolveNavigationInput(target, delta, allowDetour));
        return false;
    }

    private Vector2 ResolveNavigationInput(Vector3 target, Vector3 delta, bool allowDetour)
    {
        float remainingDistance = delta.magnitude;
        float now = Time.unscaledTime;
        if (!_hasNavigationTarget || (target - _navigationTarget).sqrMagnitude > 0.01f)
        {
            _navigationTarget = target;
            _lastNavigationDistance = remainingDistance;
            _lastNavigationProgressAt = now;
            _detourUntil = 0f;
            _nextDetourDuration = InitialMoveDetourSeconds;
            _detourHeadingIndex = -1;
            _detourCount = 0;
            _hasNavigationTarget = true;
        }
        else if (remainingDistance + MoveProgressEpsilonMeters < _lastNavigationDistance)
        {
            _lastNavigationDistance = remainingDistance;
            _lastNavigationProgressAt = now;
            if (_detourUntil <= now)
            {
                _nextDetourDuration = InitialMoveDetourSeconds;
                _detourHeadingIndex = -1;
            }
        }

        Vector2 directInput = new(delta.x, delta.z);
        directInput.Normalize();
        _lastNavigationDirectInput = directInput;
        if (!allowDetour)
            _detourUntil = 0f;
        if (_detourUntil > 0f && now >= _detourUntil)
        {
            _detourUntil = 0f;
            _lastNavigationProgressAt = now;
        }
        if (allowDetour && _detourUntil <= 0f && now - _lastNavigationProgressAt >= MoveStallSeconds)
        {
            // 衝突で直進が止まったときも座標は変更せず、通常と同じ MoveInputPacket で
            // 左右、後方斜め、後方の順に壁際から抜ける向きを探索する。
            _detourHeadingIndex = (_detourHeadingIndex + 1) % 5;
            _detourUntil = now + _nextDetourDuration;
            _nextDetourDuration = Mathf.Min(_nextDetourDuration * 2f, MaximumMoveDetourSeconds);
            _lastNavigationProgressAt = now;
            _detourCount++;
        }
        bool detouring = now < _detourUntil;
        _lastNavigationDetourInput = detouring ? ResolveDetourInput(directInput) : Vector2.zero;
        _lastNavigationInput = detouring ? _lastNavigationDetourInput : directInput;
        return _lastNavigationInput;
    }

    private Vector2 ResolveDetourInput(Vector2 directInput)
    {
        Vector2 left = new(-directInput.y, directInput.x);
        Vector2 right = -left;
        // 同じ壁面に横入力だけが塞がれても、後方斜めへ下がって角を探す。すべて通常の MoveInput 軸です。
        Vector2 detour = _detourHeadingIndex switch
        {
            0 => left,
            1 => right,
            2 => left - directInput,
            3 => right - directInput,
            _ => -directInput,
        };
        return detour.normalized;
    }

    private void ResetNavigation()
    {
        _hasNavigationTarget = false;
        _detourUntil = 0f;
        _nextDetourDuration = InitialMoveDetourSeconds;
        _detourHeadingIndex = -1;
        _lastNavigationDetourInput = Vector2.zero;
    }

    private void BeginNodeOperation(string nodeId, string label, Func<bool> complete, Phase next, string m04Checkpoint = "")
    {
        if (complete())
        {
            Record(label, true, "state-synchronized");
            BeginOrFinishM04(next, m04Checkpoint);
            return;
        }
        if (_awaitingOperation)
            return;
        if (!_interactions.TryDevelopmentInteractFixedNode(nodeId))
        {
            Fail($"cannot-start:{label}");
            return;
        }
        _expectedOperation = label;
        _awaitingOperation = true;
    }

    private void RepeatNodeOperationUntil(string nodeId, string label, Func<bool> complete, Phase next, string m04Checkpoint = "")
    {
        if (complete())
        {
            Record(label, true, "required-objective-count-reached");
            BeginOrFinishM04(next, m04Checkpoint);
            return;
        }
        if (_awaitingOperation)
            return;
        if (!_interactions.TryDevelopmentInteractFixedNode(nodeId))
        {
            Fail($"cannot-start:{label}");
            return;
        }
        _expectedOperation = label;
        _awaitingOperation = true;
    }

    private void BeginEquipOperation()
    {
        if (ObjectiveProgress(PreparationQuestId, 4) >= 1 &&
            string.Equals(_inventory.GetEquipped(ClientEquipmentSlot.Body), "armor_trail", StringComparison.Ordinal))
        {
            Record("equip-armor", true, "authoritative-body-equipment-synchronized");
            BeginOrFinishM04(IsM05 ? Phase.M05UnequipArmor : Phase.MoveToRequesterForPreparationClaim, "equip-complete");
            return;
        }
        if (_awaitingOperation)
            return;
        TryBeginEquipThroughBagUi("equip-armor");
    }

    private void BeginEquipOperationForM03()
    {
        if (string.Equals(_inventory.GetEquipped(ClientEquipmentSlot.Body), "armor_trail", StringComparison.Ordinal))
        {
            Record("m03-equip-before-accept", true, "authoritative-body-equipment-synchronized");
            Begin(Phase.MoveToRequesterForM03Acceptance);
            return;
        }
        if (_awaitingOperation)
            return;
        TryBeginEquipThroughBagUi("m03-equip-before-accept");
    }

    private void BeginM05UnequipOperation()
    {
        if (string.IsNullOrEmpty(_inventory.GetEquipped(ClientEquipmentSlot.Body)))
        {
            Record("m05-unequip-armor", true, "authoritative-body-equipment-cleared");
            Begin(Phase.M05DiscardArmor);
            return;
        }
        if (_awaitingOperation)
            return;
        if (!_client.TrySendAdventureUnequip((int)ClientEquipmentSlot.Body))
        {
            Fail("cannot-start:m05-unequip-armor");
            return;
        }
        _expectedOperation = "m05-unequip-armor";
        _awaitingOperation = true;
    }

    private void DiscardM05Armor()
    {
        if (string.Equals(_inventory.GetEquipped(ClientEquipmentSlot.Body), "armor_trail", StringComparison.Ordinal))
        {
            Fail("m05-discard-armor-still-equipped");
            return;
        }

        ClientInventorySlotView armorSlot = _inventory.GetSlots().FirstOrDefault(candidate =>
            string.Equals(candidate.ItemId, "armor_trail", StringComparison.Ordinal) && candidate.Count > 0);
        if (armorSlot == null)
        {
            if (_discardRequested)
            {
                Record("m05-discard-armor", true, "inventory-slot-cleared-by-authoritative-update");
                Begin(Phase.M05MoveToOre);
            }
            return;
        }
        if (_discardRequested)
            return;

        // BagMenuPage の Shift+click と同じ既存 ClientInventorySystem 経路。Adventure permit の
        // 業務状態を迂回せず、Gateway が返す inventory snapshot を待って次へ進む。
        _inventory.RequestDiscard(armorSlot.SlotIndex);
        _discardRequested = true;
        Record("m05-discard-armor-request", true, $"slot={armorSlot.SlotIndex}");
    }

    private void BeginEquipOperationForM05()
    {
        if (string.Equals(_inventory.GetEquipped(ClientEquipmentSlot.Body), "armor_trail", StringComparison.Ordinal))
        {
            Record("m05-reequip-armor", true, "authoritative-body-equipment-restored");
            Begin(Phase.MoveToRequesterForPreparationClaim);
            return;
        }
        if (_awaitingOperation)
            return;
        TryBeginEquipThroughBagUi("m05-reequip-armor");
    }

    private void BeginUnequipOperation()
    {
        if (string.IsNullOrEmpty(_inventory.GetEquipped(ClientEquipmentSlot.Body)))
        {
            Record("defense-unquip", true, "authoritative-body-equipment-cleared");
            Begin(Phase.ObserveUnarmoredGuardianHit);
            return;
        }
        if (_awaitingOperation)
            return;
        if (!_client.TrySendAdventureUnequip((int)ClientEquipmentSlot.Body))
        {
            Fail("cannot-start:defense-unquip");
            return;
        }
        _expectedOperation = "defense-unquip";
        _awaitingOperation = true;
    }

    private void BeginEquipOperationForComparison()
    {
        if (string.Equals(_inventory.GetEquipped(ClientEquipmentSlot.Body), "armor_trail", StringComparison.Ordinal))
        {
            Record("defense-reequip", true, "authoritative-body-equipment-restored");
            Begin(Phase.ObserveArmoredGuardianHit);
            return;
        }
        if (_awaitingOperation)
            return;
        TryBeginEquipThroughBagUi("defense-reequip");
    }

    private void TryBeginEquipThroughBagUi(string operation)
    {
        if (!string.Equals(_equipUiOperation, operation, StringComparison.Ordinal))
        {
            _equipUiOperation = operation;
            _lastEquipUiReadiness = "waiting-for-bag-ui";
            _equipUiReadinessChecks = 0;
            _equipUiClickAttempts = 0;
            _equipUiRowClickAttempts = 0;
            _equipUiActionClickAttempts = 0;
            _equipUiRowSelected = false;
            _equipNotReadyRetries = 0;
            _nextEquipAttemptAt = 0f;
        }
        if (Time.unscaledTime < _nextEquipAttemptAt)
        {
            _lastEquipUiReadiness = "not-ready-retry-backoff";
            return;
        }

        _equipUiReadinessChecks++;
        if (_commandMenu == null)
        {
            _lastEquipUiReadiness = "command-menu-not-ready";
            return;
        }
        if (!_commandMenu.TryOpenPage("bag"))
        {
            _lastEquipUiReadiness = "bag-page-not-registered";
            return;
        }
        _bagMenu ??= FindFirstObjectByType<FrostBagPage>();
        if (_bagMenu == null)
        {
            _lastEquipUiReadiness = "bag-page-not-ready";
            return;
        }
        if (!_equipUiRowSelected)
        {
            if (!_bagMenu.TrySelectItemForPrimaryAction("armor_trail", out string rowReadiness))
            {
                _lastEquipUiReadiness = rowReadiness;
                return;
            }

            _lastEquipUiReadiness = "bag-row-clicked-awaiting-action";
            _equipUiRowClickAttempts++;
            _equipUiRowSelected = true;
            return;
        }
        if (!_bagMenu.TryClickSelectedPrimaryAction("armor_trail", out string actionReadiness))
        {
            _lastEquipUiReadiness = actionReadiness;
            return;
        }

        _lastEquipUiReadiness = actionReadiness;
        _equipUiClickAttempts++;
        _equipUiActionClickAttempts++;
        // バッグ行の選択後、通常主操作を通って要求を送信済み。
        // 次の移動フェーズを UI モーダルで塞がないよう、操作後に閉じる。
        _commandMenu.Close(force: true);
        _expectedOperation = operation;
        _awaitingOperation = true;
    }

    private void ObserveGuardianDamage(bool armored, Phase next)
    {
        int observed = armored ? _armoredDamage : _unarmoredDamage;
        if (observed >= 0)
        {
            Record(armored ? "defense-armored-hit" : "defense-unarmored-hit", true, $"damage={observed}");
            if (armored && !DefenseSamplesUseSameGuardian())
            {
                Fail($"defense-guardian-lifecycle-mismatch:{_defenseSampleGuardianEntityId}:{_defenseSampleGuardianSpawnGeneration}:{_defenseGuardianEntityId}:{_defenseGuardianSpawnGeneration}");
                return;
            }
            if (armored && (_unarmoredDamage != GuardianAttackDamage ||
                            _armoredDamage != GuardianAttackDamage - ArmorTrailDamageReduction))
            {
                Fail($"defense-delta:{_unarmoredDamage}:{_armoredDamage}");
                return;
            }
            Begin(next);
            return;
        }
        MoveToPosition(GuardianPosition);
    }

    private void FightAt(Vector3 target, Func<bool> complete, Phase next, string m04Checkpoint = "")
    {
        if (complete())
        {
            Record(_phase == Phase.DefeatGuardian ? "defeat-guardian" : "defeat-practice-slime", true, "quest-kill-objective-synchronized");
            BeginOrFinishM04(next, m04Checkpoint);
            return;
        }
        if (_phase == Phase.DefeatGuardian)
        {
            ObserveGuardianVitalStatus();
            if (_guardianLocalDeathObserved)
            {
                _client.SetDevelopmentAutomationMoveInput(Vector2.zero);
                return;
            }
            if (!TryResolveGuardianFightTarget(out target))
            {
                RecoverGuardianTargetVisibility();
                return;
            }
        }

        GameObject player = _client.HasLocalEntity ? NetworkEntityManager.GetEntity(_client.LocalEntityId) : null;
        if (player == null)
            return;

        if (_phase == Phase.DefeatGuardian)
            DriveGuardianSkills();

        Vector3 delta = target - player.transform.position;
        delta.y = 0f;
        if (delta.sqrMagnitude > AttackRangeMeters * AttackRangeMeters)
        {
            _client.SetDevelopmentAutomationMoveInput(new Vector2(delta.x, delta.z).normalized);
            if (_phase == Phase.DefeatGuardian)
                TrySendScheduledGuardianDodge(delta);
            return;
        }
        _client.SetDevelopmentAutomationMoveInput(Vector2.zero);
        _client.SendAttackRequest(delta.normalized);
        if (_phase == Phase.DefeatGuardian)
        {
            TrySendScheduledGuardianDodge(delta);
            _guardianAttackRequestCount++;
        }
    }

    /// <summary>
    /// Guardian 戦では権威 Status を読むだけで、回復や防御そのものは ClientSkillSystem の通常要求に委ねる。
    /// 同一 session の保留中スキルを競合させないため、各要求は十分な間隔を空け、HP が危険なら回復を優先する。
    /// </summary>
    private void DriveGuardianSkills()
    {
        float now = Time.unscaledTime;
        if (now < _nextGuardianSkillRequestAt)
            return;

        if (ShouldRequestGuardianHeal(_status?.CurrentHealth ?? 0, _status?.MaxHealth ?? 0) &&
            TryRequestGuardianSkill("skill_heal", ref _nextGuardianHealAt, GuardianHealRetrySeconds,
                ref _guardianHealRequestCount))
        {
            return;
        }
        if (TryRequestGuardianSkill("skill_guard", ref _nextGuardianGuardAt, GuardianGuardRetrySeconds,
                ref _guardianGuardRequestCount))
        {
            return;
        }
        TryRequestGuardianSkill("skill_power_strike", ref _nextGuardianPowerStrikeAt, GuardianPowerStrikeRetrySeconds,
            ref _guardianPowerStrikeRequestCount);
    }

    private bool TryRequestGuardianSkill(string skillId, ref float nextAttemptAt, float retrySeconds, ref int attempts)
    {
        if (_skills == null || Time.unscaledTime < nextAttemptAt)
            return false;

        ClientSkillView skill = _skills.GetOrderedSkills().FirstOrDefault(view =>
            string.Equals(view.SkillId, skillId, StringComparison.Ordinal));
        if (skill == null || !skill.IsUnlocked)
            return false;

        _skills.RequestUse(skillId);
        attempts++;
        nextAttemptAt = Time.unscaledTime + retrySeconds;
        _nextGuardianSkillRequestAt = Time.unscaledTime + GuardianSkillRequestGapSeconds;
        return true;
    }

    private void ObserveGuardianVitalStatus()
    {
        if (_status == null)
            return;

        _guardianLastKnownHealth = _status.CurrentHealth;
        _guardianLastKnownMaxHealth = _status.MaxHealth;
        bool wasDead = _guardianLocalDeathObserved;
        bool dead = _status.CurrentHealth <= 0;
        if (dead && !wasDead)
            _guardianLocalDeathCount++;
        else if (!dead && wasDead)
        {
            _guardianLocalRespawnCount++;
            if (CanExtendGuardianPhaseForRespawn(wasDead, dead, _guardianRespawnPhaseDeadlineExtended))
            {
                // A confirmed respawn may occur outside the guardian's interest range. Permit one full,
                // bounded MoveInput recovery trip instead of burning the combat phase's old deadline.
                _phaseStartedAt = Time.unscaledTime;
                _guardianRespawnPhaseDeadlineExtended = true;
                _guardianRespawnPhaseDeadlineExtensionCount++;
                Record("guardian-respawn-recovery", true, "phase-deadline-extended");
            }
        }
        _guardianLocalDeathObserved = dead;
    }

    public static bool CanExtendGuardianPhaseForRespawn(bool wasDead, bool isDead, bool alreadyExtended)
        => wasDead && !isDead && !alreadyExtended;

    /// <summary>
    /// Respawn anchor が interest 外なら、guardian を復元するために static spawn へ実 MoveInput だけで戻る。
    /// entity が再可視化するまでは攻撃も skill も送らない。
    /// </summary>
    private void RecoverGuardianTargetVisibility()
    {
        if (!_client.HasLocalEntity)
            return;

        _guardianMissingRecoveryMoveFrameCount++;
        _guardianMissingRecoveryReachedSpawn = MoveToPosition(
            GuardianPosition,
            AttackRangeMeters,
            allowDetour: false);
    }

    /// <summary>telegraph release の直前に 0.25 秒の回避無敵が重なるよう、受信時の残時間から一度だけ予約する。</summary>
    public static float CalculateGuardianDodgeDueAt(float now, float remainingSeconds)
        => now + Mathf.Max(0f, remainingSeconds - GuardianDodgeLeadSeconds);

    /// <summary>即時回復は瀕死ではなく、次の guardian hit 前に余裕を持って要求する。</summary>
    public static bool ShouldRequestGuardianHeal(int currentHealth, int maxHealth)
        // float の 0.7f * 100 は 69.999… になり得るため、閾値判定は整数比で行う（≤70%）。
        => currentHealth > 0 && maxHealth > 0 && (long)currentHealth * 100 <= (long)maxHealth * GuardianHealHealthPercent;

    private void TrySendScheduledGuardianDodge(Vector3 delta)
    {
        if (_guardianDodgeDueAt < 0f || Time.unscaledTime < _guardianDodgeDueAt)
            return;
        if (Time.unscaledTime > _guardianDodgeDueAt + GuardianDodgeAttemptWindowSeconds)
        {
            _guardianDodgeMissedWindowCount++;
            ClearScheduledGuardianDodge();
            return;
        }

        Vector3 dodge = Vector3.Cross(Vector3.up, delta.normalized);
        if ((_guardianDodgeRequestCount & 1) != 0)
            dodge = -dodge;
        _client.SendDodgeRequest(dodge);
        _guardianDodgeRequestCount++;
        ClearScheduledGuardianDodge();
    }

    private void ClearScheduledGuardianDodge()
    {
        _guardianDodgeDueAt = -1f;
        _guardianDodgeEntityId = -1;
        _guardianDodgeSpawnGeneration = -1;
        _guardianDodgeActionId = -1;
    }

    /// <summary>
    /// Guardian は防御比較中に追跡移動するため、spawn 座標ではなく lifecycle に束縛した
    /// network entity の現在座標だけへ攻撃入力を送る。despawn 後は次の spawn/telegraph を待つ。
    /// </summary>
    private bool TryResolveGuardianFightTarget(out Vector3 target)
    {
        target = default;
        GameObject guardian = _defenseGuardianEntityId >= 0
            ? NetworkEntityManager.GetEntity(_defenseGuardianEntityId)
            : null;
        if (guardian == null)
        {
            _guardianTargetMissingFrames++;
            if (!_guardianTargetAwaitingReacquire)
            {
                _guardianTargetAwaitingReacquire = true;
                _guardianTargetReacquireCount++;
            }
            return false;
        }

        _guardianTargetAwaitingReacquire = false;
        target = guardian.transform.position;
        _lastGuardianAttackTarget = target;
        return true;
    }

    private void OnAdventureOperationCompleted(AdventureOperationResultPacket packet)
    {
        if (!_awaitingOperation || packet == null)
            return;
        _awaitingOperation = false;
        RecordAdventureOperationTrace(packet);
        if (!packet.Succeeded)
        {
            // Gathering cooldown is an expected, terminal operation. It consumed a sequence but must not
            // be mistaken for a successful objective; retry on a later frame with the current permit.
            if (string.Equals(packet.ResultCode, "OnCooldown", StringComparison.Ordinal))
            {
                Record(_expectedOperation, false, "cooldown-retry");
                return;
            }
            if (string.Equals(packet.ResultCode, "NotReady", StringComparison.Ordinal) &&
                IsEquipOperation(_expectedOperation) && _equipNotReadyRetries < MaximumEquipNotReadyRetries)
            {
                _equipNotReadyRetries++;
                _nextEquipAttemptAt = Time.unscaledTime + EquipNotReadyRetryDelaySeconds;
                _lastEquipUiReadiness = "operation-not-ready-retry";
                Record(_expectedOperation, false, $"not-ready-retry-{_equipNotReadyRetries}");
                return;
            }
            Fail($"operation-failed:{_expectedOperation}:{packet.ResultCode}");
            return;
        }
        Record(_expectedOperation, true, packet.ResultCode);
    }

    private void RecordAdventureOperationTrace(AdventureOperationResultPacket packet)
    {
        _adventureOperationTrace.Add(new AdventureOperationTrace
        {
            Operation = _expectedOperation,
            Sequence = packet.OperationSequence,
            ResultCode = SanitizeOperationDiagnostic(packet.ResultCode),
            Message = SanitizeOperationDiagnostic(packet.Message),
            SequenceConsumed = packet.SequenceConsumed,
            Retryable = packet.Retryable,
            ClientNextSequence = _client?.AdventureOperationNextSequence ?? 0,
            ClientPermitEpoch = _client?.AdventureOperationPermitEpoch ?? 0,
            ClientInFlightSequence = _client?.AdventureOperationInFlightSequence ?? 0,
            ClientInFlightKind = _client?.AdventureOperationInFlightKind ?? string.Empty,
        });
        const int maximumTraceEntries = 12;
        if (_adventureOperationTrace.Count > maximumTraceEntries)
            _adventureOperationTrace.RemoveAt(0);
    }

    private static string SanitizeOperationDiagnostic(string value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        const int maximumLength = 160;
        var builder = new System.Text.StringBuilder(Mathf.Min(value.Length, maximumLength));
        for (int index = 0; index < value.Length && builder.Length < maximumLength; index++)
        {
            char character = value[index];
            if (char.IsLetterOrDigit(character) || character is ' ' or ':' or '-' or '_' or '.')
                builder.Append(character);
        }
        return builder.ToString();
    }

    private static bool IsEquipOperation(string operation)
        => string.Equals(operation, "equip-armor", StringComparison.Ordinal) ||
           string.Equals(operation, "m03-equip-before-accept", StringComparison.Ordinal) ||
           string.Equals(operation, "m05-reequip-armor", StringComparison.Ordinal) ||
           string.Equals(operation, "defense-reequip", StringComparison.Ordinal);

    public void RegisterPacketHandlers(NetPacketProcessor processor)
    {
        processor.SubscribeReusable<EntityDamagedPacket>(OnEntityDamaged);
        processor.SubscribeReusable<DevelopmentScenarioProbePacket>(OnDeathProbeReceived);
        processor.SubscribeReusable<SpawnEntityPacket>(OnSpawnReceived);
        processor.SubscribeReusable<DespawnEntityPacket>(OnDespawnReceived);
    }

    /// <summary>同一 player への被弾でも、M02 は束縛済み guardian の攻撃だけを採用する。</summary>
    public static bool IsGuardianDamageForLocalEntity(
        EntityDamagedPacket packet,
        int localEntityId,
        int guardianEntityId)
        => packet != null && packet.Amount > 0 && localEntityId >= 0 && guardianEntityId >= 0 &&
           packet.EntityId == localEntityId && packet.AttackerEntityId == guardianEntityId;

    private void OnEntityDamaged(EntityDamagedPacket packet)
    {
        if (packet == null || _client == null || packet.EntityId != _client.LocalEntityId || packet.Amount <= 0)
            return;
        if (_phase is not (Phase.ObserveUnarmoredGuardianHit or Phase.ObserveArmoredGuardianHit))
            return;
        if (!IsGuardianDamageForLocalEntity(packet, _client.LocalEntityId, _defenseGuardianEntityId))
        {
            _defenseIgnoredAttackerDamageCount++;
            return;
        }

        if (_phase == Phase.ObserveUnarmoredGuardianHit && _unarmoredDamage < 0)
        {
            _unarmoredDamage = packet.Amount;
            _defenseSampleGuardianEntityId = _defenseGuardianEntityId;
            _defenseSampleGuardianSpawnGeneration = _defenseGuardianSpawnGeneration;
        }
        else if (_phase == Phase.ObserveArmoredGuardianHit && _armoredDamage < 0)
            _armoredDamage = packet.Amount;
    }

    private void OnSpawnReceived(SpawnEntityPacket packet)
    {
        if (packet != null && IsGuardianSpawn(packet))
            BindDefenseGuardian(packet.EntityId, spawnGeneration: -1);
        OnM06SpawnReceived(packet);
    }

    private void OnDespawnReceived(DespawnEntityPacket packet)
    {
        if (packet != null && packet.EntityId == _defenseGuardianEntityId)
        {
            _defenseGuardianEntityId = -1;
            _defenseGuardianSpawnGeneration = -1;
            _guardianTargetAwaitingReacquire = true;
        }
        OnM06DespawnReceived(packet);
    }

    private void BindDefenseGuardian(int entityId, int spawnGeneration)
    {
        if (entityId < 0)
            return;

        _defenseGuardianEntityId = entityId;
        if (spawnGeneration > 0)
            _defenseGuardianSpawnGeneration = spawnGeneration;
    }

    private bool DefenseSamplesUseSameGuardian()
        => _defenseSampleGuardianEntityId >= 0 &&
           _defenseSampleGuardianEntityId == _defenseGuardianEntityId &&
           _defenseSampleGuardianSpawnGeneration == _defenseGuardianSpawnGeneration;

    private void ProcessM05Death()
    {
        if (_deathRequestedAt <= 0f)
        {
            _client.SendDevelopmentSelfDeathRequest();
            _deathRequestedAt = Time.unscaledTime;
            Record("m05-self-death-request", true, "authenticated-development-command-sent");
            return;
        }

        SendDeathProbe();
        float elapsed = Time.unscaledTime - _deathRequestedAt;
        if (_lastDeathProbe == null)
        {
            if (elapsed > DeathProbeTimeoutSeconds)
                Fail("m05-self-death-probe-timeout");
            return;
        }

        bool deadOrPending = _lastDeathProbe.IsPendingRespawn || _lastDeathProbe.CurrentHealth <= 0;
        if (deadOrPending)
            _deathPendingObserved = true;
        if (elapsed < RespawnExpectedDelaySeconds)
            return;

        bool respawned = _deathPendingObserved && !deadOrPending && _lastDeathProbe.MaxHealth > 0 &&
                         _lastDeathProbe.CurrentHealth == _lastDeathProbe.MaxHealth;
        if (respawned)
        {
            Record("m05-self-death-respawn", true, $"health={_lastDeathProbe.CurrentHealth}/{_lastDeathProbe.MaxHealth}");
            Begin(Phase.UnequipForDefenseComparison);
            return;
        }
        if (elapsed > DeathProbeTimeoutSeconds)
            Fail("m05-self-death-respawn-contract");
    }

    private void SendDeathProbe()
    {
        if (Time.unscaledTime < _nextDeathProbeAt || !_client.HasLocalEntity || _client.NetManager.FirstPeer == null)
            return;
        _nextDeathProbeAt = Time.unscaledTime + 0.12f;
        _client.SendControlPacket(_client.NetManager.FirstPeer,
            new DevelopmentScenarioCommandRequestPacket { EntityId = _client.LocalEntityId, Command = 2 });
    }

    private void OnDeathProbeReceived(DevelopmentScenarioProbePacket packet)
    {
        if (_phase != Phase.M05RequestDeath || _client == null || packet == null || packet.EntityId != _client.LocalEntityId)
            return;
        _lastDeathProbe = new DevelopmentScenarioProbePacket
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

    private void BeginM06Observer()
    {
        if (string.IsNullOrWhiteSpace(_m06BarrierPath))
        {
            Fail("m06-missing-barrier-path");
            return;
        }
        if (!_m06BarrierWritten)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_m06BarrierPath) ?? ".");
                File.WriteAllText(_m06BarrierPath, "ready");
                _m06BarrierWritten = true;
                Record("m06-b-ready", true, "initial-full-sync-and-adventure-permit-observed");
            }
            catch (Exception exception)
            {
                Fail($"m06-barrier-write:{exception.GetType().Name}");
                return;
            }
        }
        Begin(Phase.M06MoveToOre);
    }

    private void ObserveM06Guardian()
    {
        if (!HasQuest(PreparationQuestId, ClientQuestStatus.Available) || HasQuest(GuardianQuestId, ClientQuestStatus.Active))
        {
            Fail("m06-b-personal-quest-state-changed");
            return;
        }
        if (_m06GuardianRespawned)
        {
            _result.Passed = HasQuest(PreparationQuestId, ClientQuestStatus.Available) &&
                             _inventory.GetItemCount(AdventureWorldLayout.IronOreContentId) >= 1 &&
                             _m06GuardianSpawned && _m06GuardianDespawned;
            _result.M06BUnaccepted = true;
            _result.M06BGathered = _inventory.GetItemCount(AdventureWorldLayout.IronOreContentId) >= 1;
            _result.M06GuardianSpawnObserved = _m06GuardianSpawned;
            _result.M06GuardianDespawnObserved = _m06GuardianDespawned;
            _result.M06GuardianRespawnObserved = true;
            _result.CompletedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            _phase = _result.Passed ? Phase.Complete : Phase.Failed;
            WriteResultAndQuit();
            return;
        }
        if (_m06GuardianDespawned && Time.unscaledTime - _m06GuardianDespawnedAt > 40f)
            Fail("m06-guardian-respawn-timeout");
    }

    private void OnM06SpawnReceived(SpawnEntityPacket packet)
    {
        if (!IsM06 || packet == null || !IsGuardianSpawn(packet))
            return;
        if (!_m06GuardianSpawned)
        {
            _m06GuardianSpawned = true;
            _m06GuardianEntityId = packet.EntityId;
            Record("m06-guardian-spawn", true, $"entity={packet.EntityId}");
            return;
        }
        if (_m06GuardianDespawned && packet.EntityId != _m06GuardianEntityId &&
            Time.unscaledTime - _m06GuardianDespawnedAt >= 28f)
        {
            _m06GuardianRespawned = true;
            Record("m06-guardian-respawn", true, $"entity={packet.EntityId}");
        }
    }

    private void OnM06DespawnReceived(DespawnEntityPacket packet)
    {
        if (!IsM06 || packet == null || !_m06GuardianSpawned || packet.EntityId != _m06GuardianEntityId)
            return;
        _m06GuardianDespawned = true;
        _m06GuardianDespawnedAt = Time.unscaledTime;
        Record("m06-guardian-despawn", true, $"entity={packet.EntityId}");
    }

    private static bool IsGuardianSpawn(SpawnEntityPacket packet)
        => !string.IsNullOrWhiteSpace(packet.EntityType) &&
           packet.EntityType.IndexOf("TrailGuardian", StringComparison.OrdinalIgnoreCase) >= 0;

    private int ObjectiveProgress(string questId, int index)
    {
        ClientQuestView quest = FindQuest(questId);
        return quest != null && index >= 0 && index < quest.Objectives.Count ? (int)quest.Objectives[index].Progress : 0;
    }

    private bool HasQuest(string questId, ClientQuestStatus status)
        => FindQuest(questId)?.Status == status;

    private ClientQuestView FindQuest(string questId)
        => _quests?.GetOrderedQuests().FirstOrDefault(quest => string.Equals(quest.QuestId, questId, StringComparison.Ordinal));

    private static AdventureTrailNodeMarker FindMarker(string nodeId)
        => FindObjectsByType<AdventureTrailNodeMarker>(FindObjectsInactive.Exclude, FindObjectsSortMode.None)
            .FirstOrDefault(marker => marker != null && string.Equals(marker.NodeId, nodeId, StringComparison.Ordinal));

    private void Begin(Phase phase)
    {
        _phase = phase;
        _phaseStartedAt = Time.unscaledTime;
        _awaitingOperation = false;
        _expectedOperation = string.Empty;
        if (phase == Phase.DefeatGuardian)
        {
            _nextGuardianGuardAt = 0f;
            _nextGuardianHealAt = 0f;
            _nextGuardianPowerStrikeAt = 0f;
            _nextGuardianSkillRequestAt = 0f;
            _guardianLocalDeathObserved = false;
            _guardianRespawnPhaseDeadlineExtended = false;
            _guardianMissingRecoveryReachedSpawn = false;
            ClearScheduledGuardianDodge();
        }
        if (phase == Phase.Complete)
        {
            _client?.SetDevelopmentAutomationMoveInput(Vector2.zero);
            _result.Passed = HasQuest(PreparationQuestId, ClientQuestStatus.Claimed) && HasQuest(GuardianQuestId, ClientQuestStatus.Claimed);
            _result.Failure = _result.Passed ? string.Empty : "terminal-state-mismatch";
            _result.FinalPreparationStatus = FindQuest(PreparationQuestId)?.Status.ToString() ?? string.Empty;
            _result.FinalGuardianStatus = FindQuest(GuardianQuestId)?.Status.ToString() ?? string.Empty;
            _result.UnarmoredGuardianDamage = _unarmoredDamage;
            _result.ArmoredGuardianDamage = _armoredDamage;
            CaptureDefenseDamageDiagnostics();
            CaptureM05ResultFacts();
            CaptureM08Snapshot();
            CaptureM07ResultFacts();
            if (IsM07 && !_result.M07TelemetryPassed)
            {
                _result.Passed = false;
                _result.Failure = "m07-telegraph-telemetry-mismatch";
            }
            _result.CompletedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            _phase = _result.Passed ? Phase.Complete : Phase.Failed;
            WriteResultAndQuit();
        }
    }

    private void FinishM03()
    {
        ClientQuestView preparation = FindQuest(PreparationQuestId);
        bool recovered = preparation?.Status == ClientQuestStatus.Active && preparation.Objectives.Count == 5 &&
                         preparation.Objectives[0].IsSatisfied && preparation.Objectives[1].IsSatisfied &&
                         !preparation.Objectives[2].IsSatisfied && preparation.Objectives[3].IsSatisfied &&
                         preparation.Objectives[4].IsSatisfied;
        _result.Passed = recovered;
        _result.Failure = recovered ? string.Empty : "m03-recovery-state-mismatch";
        _result.FinalPreparationStatus = preparation?.Status.ToString() ?? string.Empty;
        _result.CompletedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        Record("m03-recovery", recovered, recovered ? "preaccept-material-craft-equip-recovered-monotonically" : "objective-state-mismatch");
        _phase = recovered ? Phase.Complete : Phase.Failed;
        WriteResultAndQuit();
    }

    private bool IsM03 => string.Equals(_scenario, M03Scenario, StringComparison.OrdinalIgnoreCase);
    private bool IsM04 => string.Equals(_scenario, M04Scenario, StringComparison.OrdinalIgnoreCase);
    private bool IsM04Restore => IsM04 && string.Equals(_m04Mode, "restore", StringComparison.OrdinalIgnoreCase);
    private bool IsM05 => string.Equals(_scenario, M05Scenario, StringComparison.OrdinalIgnoreCase);
    private bool IsM06 => string.Equals(_scenario, M06Scenario, StringComparison.OrdinalIgnoreCase);
    private bool IsM07 => string.Equals(_scenario, M07Scenario, StringComparison.OrdinalIgnoreCase);
    private bool IsM08 => string.Equals(_scenario, M08Scenario, StringComparison.OrdinalIgnoreCase);

    private void CaptureM07Telemetry()
    {
        if (!IsM07)
            return;

        if (Time.unscaledTime >= _nextM07PingAt)
        {
            _nextM07PingAt = Time.unscaledTime + 0.5f;
            int ping = _client.PingMilliseconds;
            if (ping >= 0)
                _m07PingSamples.Add(ping);
        }

        foreach (M07TelegraphTrace trace in _m07Telegraphs.Values)
        {
            if (trace.AcceptedStarts > trace.AcceptedTerminals && !trace.SilentTimeout &&
                Time.unscaledTime > trace.DeadlineAt)
            {
                trace.SilentTimeout = true;
                Record("m07-telegraph-silent-timeout", false, trace.ActionKey);
            }
        }
    }

    private void OnGuardianTelegraphObserved(ClientCombatSystem.DevelopmentGuardianTelegraphObservation observation)
    {
        // ClientCombatSystem が current boot lifecycle を照合して受理した Start だけを使うため、
        // entity ID の再利用や遅延した別 Zone の telegraph を M02 の攻撃者に誤結合しない。
        if (!IsM06 && !observation.Terminal && observation.Accepted)
            BindDefenseGuardian(observation.EntityId, observation.SpawnGeneration);

        if (_phase == Phase.DefeatGuardian && observation.Accepted &&
            observation.EntityId == _defenseGuardianEntityId &&
            observation.SpawnGeneration == _defenseGuardianSpawnGeneration)
        {
            if (!observation.Terminal)
            {
                _guardianDodgeDueAt = CalculateGuardianDodgeDueAt(Time.unscaledTime, observation.RemainingSeconds);
                _guardianDodgeEntityId = observation.EntityId;
                _guardianDodgeSpawnGeneration = observation.SpawnGeneration;
                _guardianDodgeActionId = observation.ActionId;
                _guardianDodgeScheduleCount++;
            }
            else if (_guardianDodgeEntityId == observation.EntityId &&
                     _guardianDodgeSpawnGeneration == observation.SpawnGeneration &&
                     _guardianDodgeActionId == observation.ActionId)
            {
                // Release/cancel が予約より先に届いたら、既に終わった攻撃へ遅れて dodge しない。
                ClearScheduledGuardianDodge();
            }
        }
        if (!IsM07)
            return;

        string actionKey = $"{observation.EntityId}:{observation.SpawnGeneration}:{observation.ActionId}";
        if (!_m07Telegraphs.TryGetValue(actionKey, out M07TelegraphTrace trace))
        {
            trace = new M07TelegraphTrace { ActionKey = actionKey };
            _m07Telegraphs.Add(actionKey, trace);
        }

        if (!observation.Terminal)
        {
            if (observation.Accepted)
            {
                trace.AcceptedStarts++;
                // Transport impairment can delay a release. This is only a missing-terminal detector;
                // it never changes timeline/presentation state or replays an attack.
                trace.DeadlineAt = Time.unscaledTime + Mathf.Max(1f, observation.RemainingSeconds) + 5f;
            }
            else
                trace.RejectedStarts++;
            return;
        }

        if (observation.Accepted)
        {
            trace.AcceptedTerminals++;
            trace.CancelledTerminals += observation.Cancelled ? 1 : 0;
        }
        else if (trace.AcceptedStarts == 0)
            trace.TerminalWithoutStart++;
        else
            trace.DuplicateTerminals++;
    }

    private void CaptureM07ResultFacts()
    {
        if (!IsM07)
            return;

        _result.M07PingSamples = new List<int>(_m07PingSamples);
        _result.M07PingMedianMilliseconds = Median(_m07PingSamples);
        _result.M07Telegraphs = _m07Telegraphs.Values.OrderBy(trace => trace.ActionKey, StringComparer.Ordinal).ToList();
        int starts = _result.M07Telegraphs.Sum(trace => trace.AcceptedStarts);
        int terminals = _result.M07Telegraphs.Sum(trace => trace.AcceptedTerminals);
        int duplicateTerminals = _result.M07Telegraphs.Sum(trace => trace.DuplicateTerminals);
        int terminalWithoutStart = _result.M07Telegraphs.Sum(trace => trace.TerminalWithoutStart);
        bool silent = _result.M07Telegraphs.Any(trace => trace.SilentTimeout);
        _result.M07AcceptedStarts = starts;
        _result.M07AcceptedTerminals = terminals;
        _result.M07DuplicateTerminals = duplicateTerminals;
        _result.M07TerminalWithoutStart = terminalWithoutStart;
        _result.M07SilentTimeout = silent;
        _result.M07TelemetryPassed = _result.M07PingSamples.Count > 0 && starts > 0 && starts == terminals &&
                                     duplicateTerminals == 0 && terminalWithoutStart == 0 && !silent;
    }

    private static float Median(List<int> samples)
    {
        if (samples == null || samples.Count == 0)
            return -1f;
        List<int> ordered = new(samples);
        ordered.Sort();
        int middle = ordered.Count / 2;
        return ordered.Count % 2 == 0 ? (ordered[middle - 1] + ordered[middle]) / 2f : ordered[middle];
    }

    private void DriveM08Zone(int zoneId, Vector2 input, Phase next)
    {
        _client.SetDevelopmentAutomationMoveInput(input);
        if (_client.CurrentZoneId != zoneId || !_client.HasLocalEntity)
            return;

        _client.SetDevelopmentAutomationMoveInput(Vector2.zero);
        Begin(next);
    }

    private void FinishM08()
    {
        bool complete = HasQuest(PreparationQuestId, ClientQuestStatus.Claimed) &&
                        HasQuest(GuardianQuestId, ClientQuestStatus.Claimed) &&
                        _result.M08Snapshot != null;
        _result.Passed = complete;
        _result.Failure = complete ? string.Empty : "m08-reconnect-state-mismatch";
        _result.CompletedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        _phase = complete ? Phase.Complete : Phase.Failed;
        WriteResultAndQuit();
    }

    private bool CaptureM08Snapshot()
    {
        if (!HasM04Snapshot())
            return false;

        _result.M08Snapshot = new M04ProgressSnapshot
        {
            InventorySlots = _inventory.GetSlots().OrderBy(slot => slot.SlotIndex)
                .Select(slot => $"{slot.SlotIndex}:{slot.ItemId}:{slot.Count}").ToList(),
            Quests = _quests.GetOrderedQuests().OrderBy(quest => quest.QuestId)
                .Select(quest => $"{quest.QuestId}:{quest.Status}:{string.Join(",", quest.Objectives.Select(objective => $"{objective.Progress}/{objective.Required}"))}").ToList(),
            BodyEquipment = _inventory.GetEquipped(ClientEquipmentSlot.Body),
            Experience = (int)_status.Experience,
            Level = _status.Level,
            TotalQuestExperience = (int)_quests.TotalExperience,
        };
        return true;
    }

    private void BeginOrFinishM04(Phase next, string completedCheckpoint)
    {
        if (IsM04 && string.Equals(_m04Checkpoint, completedCheckpoint, StringComparison.OrdinalIgnoreCase))
        {
            FinishM04Seed();
            return;
        }
        Begin(next);
    }

    private void FinishM04Seed()
    {
        _result.Passed = HasM04Snapshot();
        _result.Failure = _result.Passed ? string.Empty : "m04-seed-sync-incomplete";
        _result.M04Mode = "seed";
        _result.M04Checkpoint = _m04Checkpoint;
        CaptureM04Snapshot();
        _result.CompletedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        _phase = _result.Passed ? Phase.Complete : Phase.Failed;
        WriteResultAndQuit();
    }

    private void FinishM04Restore()
    {
        _result.Passed = HasM04Snapshot();
        _result.Failure = _result.Passed ? string.Empty : "m04-restore-sync-incomplete";
        _result.M04Mode = "restore";
        _result.M04Checkpoint = _m04Checkpoint;
        CaptureM04Snapshot();
        _result.CompletedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        _phase = _result.Passed ? Phase.Complete : Phase.Failed;
        WriteResultAndQuit();
    }

    private bool HasM04Snapshot()
        => _inventory != null && _inventory.GetSlots().Count == ClientInventorySystem.SlotCount && _quests != null &&
           _quests.GetOrderedQuests().Count > 0 && _status != null;

    private void CaptureM04Snapshot()
    {
        if (!IsM04 || !HasM04Snapshot())
            return;
        _result.M04Snapshot = new M04ProgressSnapshot
        {
            InventorySlots = _inventory.GetSlots().OrderBy(slot => slot.SlotIndex)
                .Select(slot => $"{slot.SlotIndex}:{slot.ItemId}:{slot.Count}").ToList(),
            Quests = _quests.GetOrderedQuests().OrderBy(quest => quest.QuestId)
                .Select(quest => $"{quest.QuestId}:{quest.Status}:{string.Join(",", quest.Objectives.Select(objective => $"{objective.Progress}/{objective.Required}"))}").ToList(),
            BodyEquipment = _inventory.GetEquipped(ClientEquipmentSlot.Body),
            Experience = (int)_status.Experience,
            Level = _status.Level,
            TotalQuestExperience = (int)_quests.TotalExperience,
        };
    }

    private void CaptureM05ResultFacts()
    {
        _result.M05DiscardRecovered = IsM05 && string.Equals(_inventory?.GetEquipped(ClientEquipmentSlot.Body), "armor_trail", StringComparison.Ordinal);
        _result.M05DeathPendingObserved = _deathPendingObserved;
        _result.M05DeathRespawned = IsM05 && _lastDeathProbe != null && _deathPendingObserved &&
                                     !_lastDeathProbe.IsPendingRespawn && _lastDeathProbe.MaxHealth > 0 &&
                                     _lastDeathProbe.CurrentHealth == _lastDeathProbe.MaxHealth;
    }

    private void Record(string step, bool succeeded, string detail)
        => _result.Steps.Add(new Step { Name = step, Succeeded = succeeded, Detail = detail, AtSeconds = Time.unscaledTime - _scenarioStartedAt });

    private void Fail(string reason)
    {
        CaptureNavigationDiagnostics();
        _client?.SetDevelopmentAutomationMoveInput(Vector2.zero);
        _result.Passed = false;
        _result.Failure = reason;
        _result.FinalPreparationStatus = FindQuest(PreparationQuestId)?.Status.ToString() ?? string.Empty;
        _result.FinalGuardianStatus = FindQuest(GuardianQuestId)?.Status.ToString() ?? string.Empty;
        _result.UnarmoredGuardianDamage = _unarmoredDamage;
        _result.ArmoredGuardianDamage = _armoredDamage;
        CaptureDefenseDamageDiagnostics();
        CaptureM05ResultFacts();
        CaptureM07ResultFacts();
        _result.CompletedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        _phase = Phase.Failed;
        WriteResultAndQuit();
    }

    private void CaptureNavigationDiagnostics()
    {
        _result.NavigationPosition = _lastNavigationPosition;
        _result.NavigationTarget = _navigationTarget;
        _result.NavigationRemainingDistance = _lastNavigationRemainingDistance;
        _result.NavigationInput = _lastNavigationInput;
        _result.NavigationDirectInput = _lastNavigationDirectInput;
        _result.NavigationDetourInput = _lastNavigationDetourInput;
        _result.NavigationIsDetouring = _detourUntil > Time.unscaledTime;
        _result.NavigationSurveyRouteWaypointIndex = _villageRouteWaypointIndex;
        _result.NavigationSurveyRouteTargetNodeId = _villageRouteTargetNodeId;
        _result.NavigationSurveyRouteWaypointSkipCount = _surveyRouteWaypointSkipCount;
        _result.NavigationLastSkippedSurveyRouteWaypointIndex = _lastSkippedSurveyRouteWaypointIndex;
        _result.NavigationLastSkippedSurveyRouteWaypointDistance = _lastSkippedSurveyRouteWaypointDistance;
        _result.NavigationSurveyRouteWaypointSkips = new List<SurveyRouteWaypointSkip>(_surveyRouteWaypointSkips);
        _result.NavigationSettledNodeId = _settledNodeId;
        _result.NavigationNodeSettleSecondsRemaining = Mathf.Max(0f, _fixedNodeSettleUntil - Time.unscaledTime);
        _result.NavigationDetourCount = _detourCount;
        _result.NavigationDetourSecondsRemaining = Mathf.Max(0f, _detourUntil - Time.unscaledTime);
        _result.NavigationProgressAgeSeconds = _hasNavigationTarget
            ? Mathf.Max(0f, Time.unscaledTime - _lastNavigationProgressAt)
            : -1f;
    }

    private void WriteResultAndQuit()
    {
        try
        {
            CaptureEquipUiDiagnostics();
            Directory.CreateDirectory(Path.GetDirectoryName(_resultPath) ?? ".");
            File.WriteAllText(_resultPath, JsonUtility.ToJson(_result, true));
        }
        catch (Exception exception)
        {
            Debug.LogError($"[VS10] Could not write M-01 result: {exception.Message}");
        }
        Application.Quit(_result.Passed ? 0 : 2);
    }

    private static bool HasArgument(string name) => Array.Exists(Environment.GetCommandLineArgs(), value =>
        string.Equals(value, name, StringComparison.OrdinalIgnoreCase));

    private static bool TryGetArgument(string name, out string value)
    {
        string[] args = Environment.GetCommandLineArgs();
        for (int index = 0; index + 1 < args.Length; index++)
        {
            if (string.Equals(args[index], name, StringComparison.OrdinalIgnoreCase))
            {
                value = args[index + 1];
                return true;
            }
        }
        value = string.Empty;
        return false;
    }

    private void CaptureEquipUiDiagnostics()
    {
        _result.EquipUiOperation = _equipUiOperation;
        _result.EquipUiReadiness = _lastEquipUiReadiness;
        _result.EquipUiReadinessChecks = _equipUiReadinessChecks;
        _result.EquipUiClickAttempts = _equipUiClickAttempts;
        _result.EquipUiRowClickAttempts = _equipUiRowClickAttempts;
        _result.EquipUiActionClickAttempts = _equipUiActionClickAttempts;
        _result.EquipNotReadyRetries = _equipNotReadyRetries;
        _result.EquipRetrySecondsRemaining = Mathf.Max(0f, _nextEquipAttemptAt - Time.unscaledTime);
        _result.AdventureOperationTrace = new List<AdventureOperationTrace>(_adventureOperationTrace);
    }

    private void CaptureDefenseDamageDiagnostics()
    {
        _result.DefenseGuardianEntityId = _defenseGuardianEntityId;
        _result.DefenseGuardianSpawnGeneration = _defenseGuardianSpawnGeneration;
        _result.DefenseSampleGuardianEntityId = _defenseSampleGuardianEntityId;
        _result.DefenseSampleGuardianSpawnGeneration = _defenseSampleGuardianSpawnGeneration;
        _result.DefenseIgnoredAttackerDamageCount = _defenseIgnoredAttackerDamageCount;
        _result.GuardianTargetAwaitingReacquire = _guardianTargetAwaitingReacquire;
        _result.GuardianTargetReacquireCount = _guardianTargetReacquireCount;
        _result.GuardianTargetMissingFrames = _guardianTargetMissingFrames;
        _result.GuardianAttackRequestCount = _guardianAttackRequestCount;
        _result.GuardianDodgeRequestCount = _guardianDodgeRequestCount;
        _result.GuardianDodgeScheduleCount = _guardianDodgeScheduleCount;
        _result.GuardianDodgeMissedWindowCount = _guardianDodgeMissedWindowCount;
        _result.GuardianGuardRequestCount = _guardianGuardRequestCount;
        _result.GuardianHealRequestCount = _guardianHealRequestCount;
        _result.GuardianPowerStrikeRequestCount = _guardianPowerStrikeRequestCount;
        _result.GuardianLocalDeathCount = _guardianLocalDeathCount;
        _result.GuardianLocalRespawnCount = _guardianLocalRespawnCount;
        _result.GuardianRespawnPhaseDeadlineExtensionCount = _guardianRespawnPhaseDeadlineExtensionCount;
        _result.GuardianMissingRecoveryMoveFrameCount = _guardianMissingRecoveryMoveFrameCount;
        _result.GuardianMissingRecoveryReachedSpawn = _guardianMissingRecoveryReachedSpawn;
        _result.GuardianLastKnownHealth = _guardianLastKnownHealth;
        _result.GuardianLastKnownMaxHealth = _guardianLastKnownMaxHealth;
        _result.GuardianLastAttackTarget = _lastGuardianAttackTarget;
    }

    [Serializable]
    private sealed class Result
    {
        public bool Passed;
        public string Failure = string.Empty;
        public string CompletedUtc = string.Empty;
        public string FinalPreparationStatus = string.Empty;
        public string FinalGuardianStatus = string.Empty;
        public int UnarmoredGuardianDamage;
        public int ArmoredGuardianDamage;
        public int DefenseGuardianEntityId = -1;
        public int DefenseGuardianSpawnGeneration = -1;
        public int DefenseSampleGuardianEntityId = -1;
        public int DefenseSampleGuardianSpawnGeneration = -1;
        public int DefenseIgnoredAttackerDamageCount;
        public bool GuardianTargetAwaitingReacquire;
        public int GuardianTargetReacquireCount;
        public int GuardianTargetMissingFrames;
        public int GuardianAttackRequestCount;
        public int GuardianDodgeRequestCount;
        public int GuardianDodgeScheduleCount;
        public int GuardianDodgeMissedWindowCount;
        public int GuardianGuardRequestCount;
        public int GuardianHealRequestCount;
        public int GuardianPowerStrikeRequestCount;
        public int GuardianLocalDeathCount;
        public int GuardianLocalRespawnCount;
        public int GuardianRespawnPhaseDeadlineExtensionCount;
        public int GuardianMissingRecoveryMoveFrameCount;
        public bool GuardianMissingRecoveryReachedSpawn;
        public int GuardianLastKnownHealth = -1;
        public int GuardianLastKnownMaxHealth = -1;
        public Vector3 GuardianLastAttackTarget;
        public bool M05DiscardRecovered;
        public bool M05DeathPendingObserved;
        public bool M05DeathRespawned;
        public bool M06BUnaccepted;
        public bool M06BGathered;
        public bool M06GuardianSpawnObserved;
        public bool M06GuardianDespawnObserved;
        public bool M06GuardianRespawnObserved;
        public string M04Mode = string.Empty;
        public string M04Checkpoint = string.Empty;
        public M04ProgressSnapshot M04Snapshot;
        public M04ProgressSnapshot M08Snapshot;
        public List<int> M07PingSamples = new();
        public float M07PingMedianMilliseconds = -1f;
        public int M07AcceptedStarts;
        public int M07AcceptedTerminals;
        public int M07DuplicateTerminals;
        public int M07TerminalWithoutStart;
        public bool M07SilentTimeout;
        public bool M07TelemetryPassed;
        public List<M07TelegraphTrace> M07Telegraphs = new();
        public Vector3 NavigationPosition;
        public Vector3 NavigationTarget;
        public float NavigationRemainingDistance = -1f;
        public Vector2 NavigationInput;
        public Vector2 NavigationDirectInput;
        public Vector2 NavigationDetourInput;
        public bool NavigationIsDetouring;
        public int NavigationSurveyRouteWaypointIndex = -1;
        public string NavigationSurveyRouteTargetNodeId = string.Empty;
        public int NavigationSurveyRouteWaypointSkipCount;
        public int NavigationLastSkippedSurveyRouteWaypointIndex = -1;
        public float NavigationLastSkippedSurveyRouteWaypointDistance = -1f;
        public List<SurveyRouteWaypointSkip> NavigationSurveyRouteWaypointSkips = new();
        public string NavigationSettledNodeId = string.Empty;
        public float NavigationNodeSettleSecondsRemaining;
        public int NavigationDetourCount;
        public float NavigationDetourSecondsRemaining;
        public float NavigationProgressAgeSeconds = -1f;
        public string EquipUiOperation = string.Empty;
        public string EquipUiReadiness = string.Empty;
        public int EquipUiReadinessChecks;
        public int EquipUiClickAttempts;
        public int EquipUiRowClickAttempts;
        public int EquipUiActionClickAttempts;
        public int EquipNotReadyRetries;
        public float EquipRetrySecondsRemaining;
        public List<AdventureOperationTrace> AdventureOperationTrace = new();
        public List<Step> Steps = new();
    }

    [Serializable]
    private sealed class M04ProgressSnapshot
    {
        public List<string> InventorySlots = new();
        public List<string> Quests = new();
        public string BodyEquipment = string.Empty;
        public int Experience;
        public int Level;
        public int TotalQuestExperience;
    }

    [Serializable]
    private sealed class SurveyRouteWaypointSkip
    {
        public int Index;
        public float Distance;
    }

    [Serializable]
    private sealed class M07TelegraphTrace
    {
        public string ActionKey = string.Empty;
        public int AcceptedStarts;
        public int RejectedStarts;
        public int AcceptedTerminals;
        public int CancelledTerminals;
        public int DuplicateTerminals;
        public int TerminalWithoutStart;
        public bool SilentTimeout;
        [NonSerialized] public float DeadlineAt;
    }

    [Serializable]
    private sealed class Step
    {
        public string Name = string.Empty;
        public bool Succeeded;
        public string Detail = string.Empty;
        public float AtSeconds;
    }

    [Serializable]
    private sealed class AdventureOperationTrace
    {
        public string Operation = string.Empty;
        public long Sequence;
        public string ResultCode = string.Empty;
        public string Message = string.Empty;
        public bool SequenceConsumed;
        public bool Retryable;
        public long ClientNextSequence;
        public long ClientPermitEpoch;
        public long ClientInFlightSequence;
        public string ClientInFlightKind = string.Empty;
    }
}
#endif
