using Seamless.Progression;

namespace Seamless.Progress;

internal sealed class ProgressOptions
{
    internal const int ProtocolVersion = 1;
    internal const int MaxRequestBytes = 4 * 1024;
    internal static readonly int MaxLifecycleRecoveryRequestBytes = LifecycleRecoveryRequestLimits.MaxRequestBytes;
    internal static readonly int MaxTransportRequestBytes = checked(MaxLifecycleRecoveryRequestBytes + 1024);
    internal const int InventorySlots = 24;
    internal const long MaxGold = 1_000_000_000;
    internal const long TradeLifetimeMilliseconds = 120_000;
    internal const long CommandEpochLifetimeMilliseconds = 86_400_000;
    internal const int QueueCapacity = 8;
    internal const int MutationPerSecond = 2;
    internal const int MutationBurst = 4;
    internal const long PotionMaxStack = 99;
    internal const long MaxExperiencePerReward = 1_000_000;
    internal const long MaxStoredExperience = 1_000_000_000_000;
    internal const int MaxEnemyKillCount = 1_000_000_000;
    internal const long MaxInventoryQuantity = 1_000_000;

}
