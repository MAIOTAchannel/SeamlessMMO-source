/// <summary>
/// ゾーンの 1 フレームを構成する工程。<see cref="ZoneServerMetrics.MeasureFramePhase"/> で計時します。
///
/// フレーム予算 33.3ms の内訳を出すためのもの。interest 再計算だけは以前から個別に測っていたが、
/// それが予算の 4 割まで下がってもフレームが収まらない段があり、
/// **残りが何なのかを指す計器が無かった**（2026-09-06）。
///
/// 工程どうしは入れ子にしないこと。ここに挙がっていない処理（Unity の物理ステップなど）は
/// 「フレーム間隔 − 全工程の合計」として残差に現れる。
/// </summary>
public enum ZoneFramePhase
{
    /// <summary><c>NetManager.PollEvents</c>。受信キューの取り出しのみ。</summary>
    Poll = 0,

    /// <summary><c>ServerMovementSystem.Update</c>。保持入力を各 <c>PlayerMovement</c> へ渡す。</summary>
    MovementInput = 1,

    /// <summary><c>ServerMovementSystem.LateUpdate</c>。可視ビューワーへの移動スナップショット配信。</summary>
    MovementPublish = 2,

    /// <summary><c>GatewayConnector.RefreshAllInterests</c>。可視集合の全体再計算。</summary>
    Interest = 3,

    /// <summary><c>GatewayConnector.ReportPlayerVitals</c>。担当プレイヤーの HP 報告。</summary>
    Vitals = 4,

    /// <summary><c>GhostEntitySystem.LateUpdate</c>。他ゾーン向けゴースト配信。</summary>
    Ghost = 5,

    /// <summary>NPC の思考と移動（<c>NpcDirector</c> / <c>EnemyBase</c>）。</summary>
    Npc = 6,

    /// <summary><c>NetworkSendQueue.LateUpdate</c>。溜まった送信キューの掃き出し。</summary>
    SendFlush = 7,

    /// <summary>
    /// <c>PlayerMovement.Update</c>。1 フレーム分の移動シミュレーションと <c>CapsuleCast</c>。
    /// これはエンティティ 1 体に 1 つの MonoBehaviour として走るので、
    /// <see cref="MovementInput"/> の内側ではない。
    ///
    /// 人数ぶん計時することになるため、<c>-framePhaseDetail</c> を渡したときだけ測る。
    /// 渡さなければ 0 のまま残差へ落ちる。
    /// </summary>
    Simulate = 8,
}

/// <summary><see cref="ZoneFramePhase"/> の件数と /metrics 上のラベル。</summary>
public static class ZoneFramePhaseInfo
{
    /// <summary>/metrics の <c>phase</c> ラベル。<see cref="ZoneFramePhase"/> と同じ並び。</summary>
    public static readonly string[] Labels =
    {
        "poll",
        "movement_input",
        "movement_publish",
        "interest",
        "vitals",
        "ghost",
        "npc",
        "send_flush",
        "simulate",
    };

    /// <summary>工程の総数。</summary>
    public static int Count => Labels.Length;
}
