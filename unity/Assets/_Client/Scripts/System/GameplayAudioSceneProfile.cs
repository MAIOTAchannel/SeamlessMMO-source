using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

[CreateAssetMenu(fileName = "GameplayAudioSceneProfile", menuName = "SeamlessMMO/Audio/Gameplay Audio Scene Profile")]
public sealed class GameplayAudioSceneProfile : ScriptableObject
{
    public const string ResourcePath = "GameplayAudioSceneProfile";

    [Serializable]
    public sealed class HouseAnchor
    {
        public string RootPath;
        public Bounds SurfaceBounds;
        public GameplayAudioFootstepSurface Surface;
        public Bounds RoomBounds;
    }

    [Serializable]
    public sealed class Ambience
    {
        public string AnchorRootPath;
        public AudioClip BedClip;
        [Range(0f, 1f)] public float Level = 0.3f;
        [Range(0f, 1f)] public float BackgroundFadeIndoors = 0.55f;
        [Range(0f, 1f)] public float BirdLevel = 0.25f;
        public AudioClip[] BirdAccents;
    }

    [Serializable]
    public sealed class SceneProfile
    {
        public string SceneName;
        public HouseAnchor[] Houses;
        public Ambience Ambience;
    }

    public SceneProfile[] Scenes;

    public SceneProfile FindScene(string sceneName)
    {
        if (Scenes == null)
            return null;
        for (int index = 0; index < Scenes.Length; index++)
            if (Scenes[index] != null && string.Equals(Scenes[index].SceneName, sceneName, StringComparison.Ordinal))
                return Scenes[index];
        return null;
    }

    public static GameplayAudioSceneProfile Load() => Resources.Load<GameplayAudioSceneProfile>(ResourcePath);
}

/// <summary>同一 house room 内かを位置だけで解決する、profile runtime 専用の登録領域。</summary>
internal sealed class GameplayAudioRoomRegion : MonoBehaviour
{
    private static readonly List<GameplayAudioRoomRegion> ActiveRegions = new();
    private Bounds _localBounds;

    public void Configure(Bounds localBounds) => _localBounds = localBounds;
    private void OnEnable() { if (!ActiveRegions.Contains(this)) ActiveRegions.Add(this); }
    private void OnDisable() => ActiveRegions.Remove(this);
    private void OnDestroy() => ActiveRegions.Remove(this);

    public static bool ContainsBoth(Scene scene, Vector3 first, Vector3 second)
    {
        for (int index = ActiveRegions.Count - 1; index >= 0; index--)
        {
            GameplayAudioRoomRegion region = ActiveRegions[index];
            if (region == null) { ActiveRegions.RemoveAt(index); continue; }
            if (region.gameObject.scene == scene &&
                region._localBounds.Contains(region.transform.InverseTransformPoint(first)) &&
                region._localBounds.Contains(region.transform.InverseTransformPoint(second)))
                return true;
        }
        return false;
    }

    public static bool ContainsAny(Scene scene, Vector3 position)
    {
        for (int index = ActiveRegions.Count - 1; index >= 0; index--)
        {
            GameplayAudioRoomRegion region = ActiveRegions[index];
            if (region == null) { ActiveRegions.RemoveAt(index); continue; }
            if (region.gameObject.scene == scene &&
                region._localBounds.Contains(region.transform.InverseTransformPoint(position))) return true;
        }
        return false;
    }

    public static bool HasRegions(Scene scene)
    {
        for (int index = 0; index < ActiveRegions.Count; index++)
            if (ActiveRegions[index] != null && ActiveRegions[index].gameObject.scene == scene)
                return true;
        return false;
    }
}
