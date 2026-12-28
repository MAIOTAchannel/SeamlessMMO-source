using UnityEngine;

/// <summary>
/// プレイヤー種別に依存しない落下判定とスポーン地点への復帰処理を提供します。
/// </summary>
public static class PlayerFallRecovery
{
    public const float DefaultFallThresholdY = -20f;

    /// <summary>
    /// プレイヤーが落下判定Y座標を下回っている場合、指定したスポーン位置へ戻します。
    /// </summary>
    /// <param name="movement">復帰対象の移動コンポーネント。</param>
    /// <param name="spawnPosition">復帰先のワールド座標。</param>
    /// <param name="fallThresholdY">このY座標を下回ったときに復帰する閾値。</param>
    /// <returns>復帰処理を行った場合は <c>true</c>、それ以外は <c>false</c>。</returns>
    public static bool TryRecover(
        PlayerMovement movement,
        Vector3 spawnPosition,
        float fallThresholdY = DefaultFallThresholdY)
    {
        if (movement == null || movement.transform.position.y >= fallThresholdY)
        {
            return false;
        }

        movement.Teleport(spawnPosition);
        return true;
    }
}
