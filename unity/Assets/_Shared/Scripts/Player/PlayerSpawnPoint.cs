using UnityEngine;

/// <summary>
/// 編集用シーンでプレイヤーのスポーン位置と落下復帰閾値を指定するマーカーです。
/// </summary>
[DisallowMultipleComponent]
public sealed class PlayerSpawnPoint : MonoBehaviour
{
    [SerializeField] private float _fallThresholdY = PlayerFallRecovery.DefaultFallThresholdY;

    public Vector3 Position => transform.position;
    public float FallThresholdY => _fallThresholdY;
}
