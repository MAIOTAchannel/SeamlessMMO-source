using Prometheus;

namespace Seamless.Progress;

/// <summary>
/// 進行データの書き込みトランザクションが DB／スキーマ起因で失敗し、ロールバックされた回数を公開する。
/// remote 構成では Gateway の gateway_progress_save_failures_total が増えないため、
/// Runbook §4 の保存失敗アラートはこの指標を見る。業務上の拒否（残高不足など）は数えない。
/// </summary>
internal sealed class ProgressSaveMetrics
{
    internal const string FailureMetricName = "progress_save_failures_total";

    private static readonly Lazy<ProgressSaveMetrics> DefaultInstance = new(() => new ProgressSaveMetrics());
    private readonly Counter _failures;

    /// <summary>既定レジストリ（KestrelMetricServer が公開するもの）へ登録した共有インスタンス。</summary>
    internal static ProgressSaveMetrics Default => DefaultInstance.Value;

    internal ProgressSaveMetrics(CollectorRegistry? registry = null)
    {
        MetricFactory factory = registry is null ? Metrics.DefaultFactory : Metrics.WithCustomRegistry(registry);
        _failures = factory.CreateCounter(
            FailureMetricName,
            "Progress write transactions that failed with a database or schema error and were rolled back.",
            new CounterConfiguration { LabelNames = ["operation"] });
        // 系列を 0 で先に出しておく。初回失敗で系列が生まれると increase() が最初の 1 件を取りこぼす。
        foreach (string operation in ProgressSaveOperation.All)
            _failures.WithLabels(operation);
    }

    internal void RecordFailure(string operation) => _failures.WithLabels(operation).Inc();

    internal double FailureCount(string operation) => _failures.WithLabels(operation).Value;
}

/// <summary><see cref="ProgressSaveMetrics"/> の operation ラベル値。</summary>
internal static class ProgressSaveOperation
{
    internal const string NormalCommand = "normal_command";
    internal const string KillReward = "kill_reward";
    internal const string ServerEvent = "server_event";
    internal const string TradeCommand = "trade_command";
    internal const string SessionRegistration = "session_registration";
    internal const string GuildCommand = "guild_command";
    internal const string FriendCommand = "friend_command";
    internal const string ZonePlacement = "zone_placement";
    internal const string LifecycleRecovery = "lifecycle_recovery";

    internal static readonly string[] All =
    [
        NormalCommand, KillReward, ServerEvent, TradeCommand, SessionRegistration,
        GuildCommand, FriendCommand, ZonePlacement, LifecycleRecovery,
    ];
}
