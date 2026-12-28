using UnityEngine;

/// <summary>
/// キーボード入力の代わりに左右移動の入力を自動生成する、テスト用の「偽 Player」コンポーネント。
/// PlayerController.inputVector を上書きするだけなので、送信(Client)・サーバー権威移動(PlayerMovement)・
/// ゾーン遷移(ZoneBoundaryTrigger) はすべて通常プレイと同じ既存パスを通ります。
/// 主目的は、ゾーン境界を往復してサーバー遷移を繰り返し発生させ続ける動作確認です。
/// </summary>
public class FakePlayerInput : MonoBehaviour
{
    [Header("Auto Move")]
    [Tooltip("自動入力を有効にするか。無効にすると通常のキーボード入力に戻ります。")]
    [SerializeField] private bool enableAutoMove = true;

    [Tooltip("1 方向へ進み続ける秒数。これを過ぎると逆方向へ反転します。境界を越えられる十分な距離を確保できる値にしてください。")]
    [SerializeField] private float secondsPerDirection = 3f;

    [Tooltip("入力方向。既定の (1,0) はワールド X 方向の往復で、ZoneBoundaryTrigger の既定遷移方向に対応します。")]
    [SerializeField] private Vector2 axis = new Vector2(1f, 0f);

    [Tooltip("入力の強さ(0〜1)。1 で最大速度。")]
    [Range(0f, 1f)]
    [SerializeField] private float magnitude = 1f;

    private float timer;
    private float direction = 1f;

    /// <summary>
    /// 反転タイマーを進めながら、現在方向の左右入力を PlayerController の共有入力値へ書き込みます。
    /// </summary>
    private void Update()
    {
        if (!enableAutoMove)
        {
            return;
        }

        timer += Time.deltaTime;
        if (timer >= secondsPerDirection)
        {
            timer = 0f;
            direction = -direction;
        }

        PlayerController.inputVector = axis.normalized * (magnitude * direction);
    }

    /// <summary>
    /// 無効化時に自動入力を残さないよう、共有入力値をゼロへ戻します。
    /// </summary>
    private void OnDisable()
    {
        PlayerController.inputVector = Vector2.zero;
    }
}
