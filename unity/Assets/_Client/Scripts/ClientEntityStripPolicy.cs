using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// クライアント側で生成したエンティティから所有状態に応じて不要なコンポーネントを除去する方針。
/// </summary>
public static class ClientEntityStripPolicy
{
    private static readonly System.Type[] RemoteStripTypes =
    {
        typeof(PlayerController),
        typeof(PlayerInput),
    };

    /// <summary>
    /// Addressables から生成された直後に、所有状態に応じたコンポーネント整理が必ず走るようフックを設定します。
    /// </summary>
    public static void Install()
    {
        NetworkEntitySpawner.ConfigureSpawnedInstance = Configure;
    }

    /// <summary>
    /// クライアントでの二重シミュレーションを止め、リモート個体から入力系を除去し、所有個体だけローカルデバイスへ接続します。
    /// </summary>
    /// <param name="obj">処理対象のゲームオブジェクト。</param>
    /// <param name="isOwner">所有エンティティとして扱う場合は <c>true</c>。</param>
    private static void Configure(GameObject obj, bool isOwner)
    {
        PlayerMovement movement = obj.GetComponent<PlayerMovement>();
        if (movement != null)
        {
            movement.enabled = false;
        }

        if (!isOwner)
        {
            NetworkEntitySpawner.StripComponents(obj, RemoteStripTypes);
        }
        else
        {
            // プレハブでは PlayerInput を無効化してある（複数エンティティ同フレーム生成時の
            // キーボードデバイス競合を防ぐため）。オーナー確定後にここで有効化する。
            var pi = obj.GetComponent<PlayerInput>();
            if (pi != null)
            {
                pi.enabled = true;
                AssignLocalDevices(pi);
            }
        }
    }

    /// <summary>
    /// オーナーの PlayerInput にキーボード/マウスを明示的に確保する。
    /// Input System の自動デバイス割り当ては複数 PlayerInput が生成された履歴に依存して
    /// 不安定になり（特に N 番目のクライアントだけ取りこぼす）、SwitchCurrentControlScheme で
    /// 他ユーザーからデバイスを奪い取ることで確実にこのエンティティへ入力を結びつける。
    /// </summary>
    private static void AssignLocalDevices(PlayerInput pi)
    {
        var keyboard = Keyboard.current;
        var mouse = Mouse.current;
        if (keyboard == null || PlayerController.MobileGamepad() != null)
        {
            // モバイル端末（または -touchOverlay）: MobileInputOverlay が生成する
            // 仮想 Gamepad（On-Screen コントロールの駆動元）を明示的にペアリングする。
            // PlayerInput の自動デバイスペアリングはオーバーレイ生成前の登録時点で
            // Touchscreen のみに固定されることがあり、仮想 Gamepad が届かなくなるのを防ぐ。
            var gamepad = PlayerController.MobileGamepad();
            if (gamepad != null)
                pi.SwitchCurrentControlScheme(gamepad);
            return;
        }

        if (mouse != null)
            pi.SwitchCurrentControlScheme(keyboard, mouse);
        else
            pi.SwitchCurrentControlScheme(keyboard);
    }
}
