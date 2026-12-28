using UnityEngine;

/// <summary>
/// サーバー・クライアント・ビルド処理で共通利用するスポーン設定の検証規則です。
/// </summary>
public static class PlayerSpawnConfigurationValidator
{
    public static bool TryValidate(
        Vector3 spawnPosition,
        float fallThresholdY,
        out string validationError)
    {
        if (spawnPosition.y >= fallThresholdY)
        {
            validationError = null;
            return true;
        }

        validationError =
            $"Spawn position Y ({spawnPosition.y}) must be greater than or equal to " +
            $"the fall threshold Y ({fallThresholdY}).";
        return false;
    }
}
