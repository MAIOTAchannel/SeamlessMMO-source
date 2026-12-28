using System;
using UnityEngine;

/// <summary>シーンを編集せず、明示した anchor の局所座標へ環境演出を配置する設定です。</summary>
[CreateAssetMenu(menuName = "SeamlessMMO/Gameplay Particle Scene Profile", fileName = "GameplayParticleSceneProfile")]
public sealed class GameplayParticleSceneProfile : ScriptableObject
{
    [Serializable]
    public sealed class SceneProfileEntry
    {
        [Tooltip("対象 Scene の正確な名前。空欄の entry は実行しません。")]
        public string SceneName = string.Empty;
        [Tooltip("Scene root からの正確な Transform path。名前の部分一致検索はしません。")]
        public string TransformPath = string.Empty;
        public GameplayParticleKind Kind;
        [Tooltip("anchor.TransformPoint で world 座標へ変換する局所位置。")]
        public Vector3 LocalPosition;
        public Vector3 Normal = Vector3.up;
        [Min(0.01f)] public float Scale = 1f;
        [Min(0.05f)] public float IntervalSeconds = 1f;
    }

    public SceneProfileEntry[] Entries = Array.Empty<SceneProfileEntry>();
}
