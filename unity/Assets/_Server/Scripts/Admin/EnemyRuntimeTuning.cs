using UnityEngine;

/// <summary>
/// 管理ワールドが実行中の敵へ重ねる値です。共有 EnemyDefinition アセットは編集しないため、
/// 一時調整の保存・破棄が他ゾーンや次回起動へ漏れません。
/// </summary>
public struct EnemyRuntimeTuning
{
    public int MaxHealth;
    public int AttackDamage;
    public float MoveSpeed;
    public float DetectionRadius;
    public float AttackCooldownSec;
    public int ExperienceReward;
    public float RespawnDelaySec;

    public static EnemyRuntimeTuning None => new()
    {
        MaxHealth = -1,
        AttackDamage = -1,
        MoveSpeed = -1f,
        DetectionRadius = -1f,
        AttackCooldownSec = -1f,
        ExperienceReward = -1,
        RespawnDelaySec = -1f,
    };

    public EnemyRuntimeTuning Clamp()
    {
        MaxHealth = Mathf.Clamp(MaxHealth, -1, 1_000_000);
        AttackDamage = Mathf.Clamp(AttackDamage, -1, 1_000_000);
        MoveSpeed = Mathf.Clamp(MoveSpeed, -1f, 1_000f);
        DetectionRadius = Mathf.Clamp(DetectionRadius, -1f, 10_000f);
        AttackCooldownSec = Mathf.Clamp(AttackCooldownSec, -1f, 300f);
        ExperienceReward = Mathf.Clamp(ExperienceReward, -1, 1_000_000);
        RespawnDelaySec = Mathf.Clamp(RespawnDelaySec, -1f, 86_400f);
        return this;
    }
}
