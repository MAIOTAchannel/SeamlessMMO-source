using UnityEngine;

/// <summary>敵種別ごとの表示専用効果音を保持します。戦闘判定やネットワーク状態は変更しません。</summary>
[CreateAssetMenu(fileName = "EnemyCreatureAudioProfile", menuName = "SeamlessMMO/Audio/Enemy Creature Profile")]
public sealed class EnemyCreatureAudioProfile : ScriptableObject
{
    public AudioClip Spawn;
    public AudioClip Attack;
    public AudioClip Hurt;
    public AudioClip Death;

    [Range(0f, 1f)] public float SpawnVolume = .38f;
    [Range(0f, 1f)] public float AttackVolume = .5f;
    [Range(0f, 1f)] public float HurtVolume = .42f;
    [Range(0f, 1f)] public float DeathVolume = .55f;
    [Range(.5f, 2f)] public float Pitch = 1f;
}
