using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// Renderer を持たない結合コライダーの床だけを、アンカー相対 Bounds で明示的に指定する表面領域。
/// 同じ Scene の有効領域だけを参照し、建物名や Material 名からは推測しない。
/// </summary>
[DisallowMultipleComponent]
public sealed class GameplayAudioSurfaceRegion : MonoBehaviour
{
    private static readonly List<GameplayAudioSurfaceRegion> ActiveRegions = new();

    [SerializeField] private Bounds localBounds = new(Vector3.zero, Vector3.one);
    [SerializeField] private GameplayAudioFootstepSurface surface = GameplayAudioFootstepSurface.Default;

    public GameplayAudioFootstepSurface Surface => surface;

    /// <summary>シーン編集を伴わないランタイム profile から、領域と表面を明示的に設定する。</summary>
    public void Configure(Bounds bounds, GameplayAudioFootstepSurface resolvedSurface)
    {
        localBounds = bounds;
        surface = resolvedSurface;
    }

    private void OnEnable()
    {
        if (!ActiveRegions.Contains(this))
            ActiveRegions.Add(this);
    }

    private void OnDisable() => ActiveRegions.Remove(this);

    private void OnDestroy() => ActiveRegions.Remove(this);

    /// <summary>同一 Scene 内の最も後に有効化された領域を優先し、明示的な重なりを扱えるようにする。</summary>
    public static bool TryResolve(Scene scene, Vector3 worldPosition, out GameplayAudioFootstepSurface resolvedSurface)
    {
        for (int index = ActiveRegions.Count - 1; index >= 0; index--)
        {
            GameplayAudioSurfaceRegion region = ActiveRegions[index];
            if (region == null)
            {
                ActiveRegions.RemoveAt(index);
                continue;
            }
            if (region.gameObject.scene != scene || !region.localBounds.Contains(region.transform.InverseTransformPoint(worldPosition)))
                continue;
            resolvedSurface = region.Surface;
            return true;
        }

        resolvedSurface = GameplayAudioFootstepSurface.Default;
        return false;
    }
}
