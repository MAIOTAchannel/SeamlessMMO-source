using UnityEngine;

/// <summary>
/// フレームの先頭側を打刻します。<see cref="DefaultExecutionOrder"/> を最小にしてあるので、
/// そのフレームで最初に回る <c>Update</c> / <c>FixedUpdate</c> になります。
///
/// 終端側は <see cref="ZoneFrameSpanEnd"/> が受け持ちます。両方が付いていないと区間は出ません。
/// シーンには置かず、<c>Server.Awake</c> が実行時に足します（シーン資産のハッシュを動かさないため）。
/// </summary>
[DefaultExecutionOrder(int.MinValue)]
public sealed class ZoneFrameSpanBegin : MonoBehaviour
{
    /// <summary>そのフレームの最初の <c>Update</c> の時刻（Stopwatch tick）。</summary>
    public static long UpdateStartTimestamp { get; private set; }

    /// <summary>そのフレームの最初の <c>LateUpdate</c> の時刻（Stopwatch tick）。</summary>
    public static long LateUpdateStartTimestamp { get; private set; }

    /// <summary>その <c>FixedUpdate</c> ステップの開始時刻（Stopwatch tick）。</summary>
    public static long FixedUpdateStartTimestamp { get; private set; }

    private void Update()
    {
        UpdateStartTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
    }

    private void LateUpdate()
    {
        LateUpdateStartTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();

        long updateStart = UpdateStartTimestamp;
        long updateEnd = ZoneFrameSpanEnd.UpdateEndTimestamp;
        if (updateStart == 0 || updateEnd < updateStart)
            return;

        ZoneServerMetrics.AddFrameSpanTicks(ZoneFrameSpan.Update, updateEnd - updateStart);
        ZoneServerMetrics.AddFrameSpanTicks(
            ZoneFrameSpan.BetweenUpdateAndLateUpdate, LateUpdateStartTimestamp - updateEnd);
    }

    private void FixedUpdate()
    {
        FixedUpdateStartTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
    }
}

/// <summary>
/// フレームの終端側を打刻し、<see cref="ZoneFrameSpanBegin"/> が控えた開始時刻との差を区間として記録します。
/// <see cref="DefaultExecutionOrder"/> を最大にしてあるので、そのフレームで最後に回る
/// <c>LateUpdate</c> / <c>FixedUpdate</c> になります。
/// </summary>
[DefaultExecutionOrder(int.MaxValue)]
public sealed class ZoneFrameSpanEnd : MonoBehaviour
{
    /// <summary>そのフレームの最後の <c>Update</c> が終わった時刻（Stopwatch tick）。</summary>
    public static long UpdateEndTimestamp { get; private set; }

    private void Update()
    {
        UpdateEndTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
    }

    private void LateUpdate()
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();

        long lateUpdateStart = ZoneFrameSpanBegin.LateUpdateStartTimestamp;
        if (lateUpdateStart != 0 && now >= lateUpdateStart)
            ZoneServerMetrics.AddFrameSpanTicks(ZoneFrameSpan.LateUpdate, now - lateUpdateStart);

        long start = ZoneFrameSpanBegin.UpdateStartTimestamp;
        if (start == 0)
            return;

        ZoneServerMetrics.AddFrameSpanTicks(ZoneFrameSpan.UpdateToLateUpdate, now - start);
    }

    private void FixedUpdate()
    {
        long start = ZoneFrameSpanBegin.FixedUpdateStartTimestamp;
        if (start == 0)
            return;

        ZoneServerMetrics.AddFrameSpanTicks(
            ZoneFrameSpan.FixedUpdate,
            System.Diagnostics.Stopwatch.GetTimestamp() - start);
    }
}
