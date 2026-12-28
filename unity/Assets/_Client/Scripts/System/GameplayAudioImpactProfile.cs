using UnityEngine;

/// <summary>明示的に設定した正ダメージ命中先の材質。防具やダメージ量からは推測しない。</summary>
public enum GameplayAudioImpactSurface
{
    Flesh,
    Metal,
    Wood,
}

/// <summary>エンティティ単位で命中音の材質を選ぶ、任意の表示専用プロファイル。</summary>
[DisallowMultipleComponent]
public sealed class GameplayAudioImpactProfile : MonoBehaviour
{
    [SerializeField] private GameplayAudioImpactSurface surface = GameplayAudioImpactSurface.Flesh;

    public GameplayAudioImpactSurface Surface => surface;
}
