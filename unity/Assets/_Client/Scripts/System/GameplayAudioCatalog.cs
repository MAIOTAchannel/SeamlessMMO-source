using UnityEngine;
using UnityEngine.Audio;

/// <summary>
/// 基本アクション音・UI音・環境音・BGMをまとめる、クライアント専用の Resources カタログ。
/// 元の大容量録音ではなく、ゲーム用に最適化・音量正規化したクリップだけを参照する。
/// </summary>
[CreateAssetMenu(fileName = "GameplayAudioCatalog", menuName = "SeamlessMMO/Audio/Gameplay Audio Catalog")]
public sealed class GameplayAudioCatalog : ScriptableObject
{
    /// <summary>Resources 内での固定パス。Assets/_Client/Resources/GameplayAudioCatalog.asset に置く。</summary>
    public const string ResourcePath = "GameplayAudioCatalog";

    [Header("Default ground footsteps")]
    public AudioClip[] Footsteps;

    [Tooltip("TerrainLayer または Material で明示した草地用の足音。")]
    public AudioClip[] GrassFootsteps;

    [Tooltip("TerrainLayer または Material で明示した石・舗装・タイル用の足音。")]
    public AudioClip[] StoneFootsteps;

    [Tooltip("TerrainLayer または Material で明示した土の道・土壌用の足音。")]
    public AudioClip[] DirtFootsteps;

    [Tooltip("TerrainLayer または Material で明示した木材用の足音。")]
    public AudioClip[] WoodFootsteps;

    [Tooltip("水面メッシュ浸水時または水辺 TerrainLayer で再生する水しぶき足音。")]
    public AudioClip[] WaterFootsteps;

    [Header("Optional mixer routing")]
    public AudioMixerGroup CombatMixerGroup;
    public AudioMixerGroup FoleyMixerGroup;
    public AudioMixerGroup AmbienceMixerGroup;
    public AudioMixerGroup MusicMixerGroup;
    public AudioMixerGroup UiMixerGroup;

    [Header("Combat")]
    [Tooltip("受理済み攻撃の振り抜き時に鳴らす音。既存の Attack 参照との互換性を維持する。")]
    public AudioClip Attack;

    [Tooltip("正ダメージ通知を受けた対象が肉体の場合の命中音。")]
    public AudioClip ImpactFlesh;

    [Tooltip("正ダメージ通知を受けた対象が明示的に金属の場合の命中音。")]
    public AudioClip ImpactMetal;

    [Tooltip("正ダメージ通知を受けた対象が明示的に木材の場合の命中音。")]
    public AudioClip ImpactWood;

    [Tooltip("正ダメージ通知を受けた対象自身の被弾音。")]
    public AudioClip Hurt;

    [Tooltip("受理済み回避アクションの風切り音。")]
    public AudioClip Dodge;

    [Tooltip("受理済み防御アクションの盾・防護音。")]
    public AudioClip Guard;

    [Tooltip("受理済み回復アクションの癒し音。")]
    public AudioClip Heal;

    [Tooltip("プレイヤー死亡時の専用効果音。")]
    public AudioClip PlayerDeath;

    [Tooltip("守護者テレグラフ予兆の警告音。")]
    public AudioClip GuardianTelegraph;

    [Header("Movement Foley")]
    [Tooltip("ジャンプ離陸時の軽い効果音。")]
    public AudioClip Jump;

    [Tooltip("落下着地時の衝撃音。")]
    public AudioClip Land;

    [Header("World & Progression")]
    public AudioClip Gather;
    public AudioClip Loot;
    public AudioClip QuestAccept;
    public AudioClip QuestComplete;
    public AudioClip LevelUp;
    public AudioClip Equip;

    [Header("User Interface")]
    public AudioClip UiHover;
    public AudioClip UiClick;
    public AudioClip UiConfirm;
    public AudioClip UiCancel;
    public AudioClip UiMenuOpen;
    public AudioClip UiMenuClose;
    public AudioClip UiTabSwitch;
    public AudioClip UiError;
    public AudioClip ChatNotify;

    [Header("Ambience (Day / Night / Haunted)")]
    public AudioClip DayBed;
    public AudioClip[] DayBirdAccents;
    public AudioClip NightBed;
    public AudioClip[] NightAccents;
    public AudioClip HauntedBed;
    public AudioClip WaterStreamBed;
    public AudioClip WaterFountainBed;

    [Header("Background Music (BGM)")]
    public AudioClip BgmTitle;
    public AudioClip BgmTownDay;
    public AudioClip BgmTownNight;
    public AudioClip BgmField;
    public AudioClip BgmCombat;
    public AudioClip BgmHaunted;

    /// <summary>明示した命中材質に対応する音を返す。未設定クリップは null のままにする。</summary>
    public AudioClip ResolveImpactClip(GameplayAudioImpactSurface surface) => surface switch
    {
        GameplayAudioImpactSurface.Metal => ImpactMetal,
        GameplayAudioImpactSurface.Wood => ImpactWood,
        _ => ImpactFlesh,
    };

    /// <summary>明示 Leaves と未割当表面は既存 Footsteps を使い、Grass/Stone/Dirt/Wood/Water は明示時だけ切り替える。</summary>
    public AudioClip[] ResolveFootsteps(GameplayAudioFootstepSurface surface) => surface switch
    {
        GameplayAudioFootstepSurface.Grass when HasUsableClip(GrassFootsteps) => GrassFootsteps,
        GameplayAudioFootstepSurface.Stone when HasUsableClip(StoneFootsteps) => StoneFootsteps,
        GameplayAudioFootstepSurface.Dirt when HasUsableClip(DirtFootsteps) => DirtFootsteps,
        GameplayAudioFootstepSurface.Wood when HasUsableClip(WoodFootsteps) => WoodFootsteps,
        GameplayAudioFootstepSurface.Water when HasUsableClip(WaterFootsteps) => WaterFootsteps,
        _ => Footsteps,
    };

    private static bool HasUsableClip(AudioClip[] clips)
    {
        if (clips == null)
            return false;
        for (int index = 0; index < clips.Length; index++)
            if (clips[index] != null)
                return true;
        return false;
    }

    /// <summary>未設定のままキャッシュしないため、カタログ作成直後の最初の再生にも対応する。</summary>
    public static GameplayAudioCatalog Load() => Resources.Load<GameplayAudioCatalog>(ResourcePath);
}
