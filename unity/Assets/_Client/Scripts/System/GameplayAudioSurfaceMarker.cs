using UnityEngine;

/// <summary>Collider またはその親に置き、足音の表面を直接指定する任意の上書き。</summary>
[DisallowMultipleComponent]
public sealed class GameplayAudioSurfaceMarker : MonoBehaviour
{
    [SerializeField] private GameplayAudioFootstepSurface surface = GameplayAudioFootstepSurface.Default;

    public GameplayAudioFootstepSurface Surface => surface;
}
