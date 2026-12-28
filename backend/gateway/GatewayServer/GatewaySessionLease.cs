using System.Globalization;

namespace GatewayServer;

/// <summary>
/// セッション所有権と presence のリース長。Gateway が落ちると、他の Gateway はこの時間だけ
/// 同じセッションの引き継ぎを待つ。既定は 30 秒で、E2E のように引き継ぎを何度も待つ環境だけ
/// <c>GATEWAY_SESSION_LEASE_SECONDS</c> で短くする。延長周期と入場時のリースはこの長さから導く。
/// </summary>
internal static class GatewaySessionLease
{
    internal const string EnvironmentVariable = "GATEWAY_SESSION_LEASE_SECONDS";
    internal const int MinimumSeconds = 6;
    internal const int MaximumSeconds = 300;
    internal static readonly TimeSpan DefaultDuration = TimeSpan.FromSeconds(30);

    /// <summary>未設定なら既定値。整数秒で範囲外や不正値は起動を拒否するため false を返す。</summary>
    internal static bool TryParse(string? raw, out TimeSpan duration)
    {
        duration = DefaultDuration;
        if (raw is null)
            return true;
        if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out int seconds) ||
            seconds < MinimumSeconds || seconds > MaximumSeconds)
            return false;
        duration = TimeSpan.FromSeconds(seconds);
        return true;
    }

    /// <summary>期限の 1/3 で延長し、1〜2 回取りこぼしても失効しないようにする。</summary>
    internal static TimeSpan RenewInterval(TimeSpan duration) => duration / 3;

    /// <summary>Register 完了前の入場リース。通常の延長が始まるまでの短い区間だけ保持する。</summary>
    internal static TimeSpan AdmissionLease(TimeSpan duration) => duration / 2;
}
