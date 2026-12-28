using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// NPC transfer を有効化せず、spawn anchor を持つ既存 EnemyBase の Return state だけを使って
/// StarterTown 担当地域外へ出た敵を帰還させる opt-in guard。
/// </summary>
[DisallowMultipleComponent]
public sealed class StarterTownEnemyOwnershipGuard : MonoBehaviour
{
    [SerializeField] private string logicalZoneName = string.Empty;
#if DEVELOPMENT_BUILD
    private readonly Dictionary<int, EnemyBase.EnemyState> _tracedStates = new();
    private readonly Dictionary<int, float> _lastReturnTrace = new();
    private bool _traceEnabled;
#endif

    public string LogicalZoneName => logicalZoneName;

#if DEVELOPMENT_BUILD
    private void Awake() => _traceEnabled = string.Equals(
        LaunchArgs.GetString("-starterTownStage4EnemyTrace", "false"), "true", StringComparison.OrdinalIgnoreCase);
#endif

#if UNITY_EDITOR
    public void ConfigureForEditor(string value)
    {
        if (!StarterTownZoneTopology.TryGetZone(value, out _))
            throw new ArgumentException($"'{value}' is not a StarterTown Stage 3 zone.");
        logicalZoneName = value;
    }
#endif

    private void FixedUpdate()
    {
        if (!StarterTownZoneTopology.TryGetZone(logicalZoneName, out _))
            return;
        foreach (EnemyBase enemy in FindObjectsByType<EnemyBase>(FindObjectsSortMode.None))
        {
            if (enemy == null || enemy.gameObject.scene != gameObject.scene || enemy.IsDead)
                continue;
            if (!StarterTownZoneTopology.TryResolveOwner(enemy.transform.position, out StarterTownZoneTopology.Zone owner) ||
                !string.Equals(owner.Name, logicalZoneName, StringComparison.Ordinal))
                enemy.EnterReturn();
#if DEVELOPMENT_BUILD
            if (_traceEnabled)
            {
                int entityId = NetworkEntityManager.GetEntityId(enemy.gameObject);
                if (entityId >= 0)
                {
                    bool transition = !_tracedStates.TryGetValue(entityId, out EnemyBase.EnemyState previous) || previous != enemy.State;
                    bool returningSample = enemy.IsReturning &&
                        (!_lastReturnTrace.TryGetValue(entityId, out float last) || Time.unscaledTime - last >= 1f);
                    if (transition || returningSample)
                    {
                        _tracedStates[entityId] = enemy.State;
                        if (enemy.IsReturning) _lastReturnTrace[entityId] = Time.unscaledTime;
                        Vector3 anchor = enemy.Anchor;
                        Vector3 position = enemy.transform.position;
                        Debug.Log(FormattableString.Invariant(
                            $"STAGE4_ENEMY_TRACE zone={logicalZoneName} entity={entityId} state={enemy.State} x={position.x:R} z={position.z:R} anchorX={anchor.x:R} anchorZ={anchor.z:R} target={enemy.TargetEntityId}"));
                    }
                }
            }
#endif
        }
    }
}
