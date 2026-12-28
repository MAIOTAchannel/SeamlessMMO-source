using LiteNetLib;

namespace GatewayServer;

/// <summary>
/// Gateway 用の NetManager を生成するファクトリ。
/// 統計情報（EnableStatistics）とチャンネル数（NetChannels.Count）を確実に有効化し、
/// UDP パケット損失メトリクスが正しく収集されることを保証します（#24 再発防止）。
/// </summary>
public static class GatewayNetManagerFactory
{
    public static NetManager Create(EventBasedNetListener listener)
    {
        return new NetManager(listener)
        {
            ChannelsCount = NetChannels.Count,
            EnableStatistics = true,
        };
    }

    public static NetManager CreateZoneEvent(EventBasedNetListener listener, IChannelThreeFragmentPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var manager = new NetManager(listener)
        {
            ChannelsCount = NetChannels.ZonePeerCount,
            EnableStatistics = true,
            MtuDiscovery = false,
            MtuOverride = 0,
        };
        manager.ConfigureChannelThreeFragmentPolicy(policy);
        return manager;
    }
}
