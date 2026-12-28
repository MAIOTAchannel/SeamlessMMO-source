using UnityEngine;

/// <summary>
/// ビルド時に編集用マーカーから焼き込んだスポーン設定を保持します。
/// </summary>
[DisallowMultipleComponent]
[AddComponentMenu("")]
public sealed class PlayerSpawnRuntimeConfiguration : MonoBehaviour
{
    [SerializeField, HideInInspector] private Vector3 _spawnPosition;
    [SerializeField, HideInInspector] private float _fallThresholdY = PlayerFallRecovery.DefaultFallThresholdY;
    [SerializeField, HideInInspector] private bool _hasConfiguration;

    public bool TryGet(out Vector3 spawnPosition, out float fallThresholdY)
    {
        spawnPosition = _spawnPosition;
        fallThresholdY = _fallThresholdY;
        return _hasConfiguration;
    }

    public void Configure(Vector3 spawnPosition, float fallThresholdY)
    {
        _spawnPosition = spawnPosition;
        _fallThresholdY = fallThresholdY;
        _hasConfiguration = true;
    }
}
